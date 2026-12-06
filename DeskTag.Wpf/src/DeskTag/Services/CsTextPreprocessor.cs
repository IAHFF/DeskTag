using System.Text;
using System.Text.RegularExpressions;

namespace DeskTag.Services;

/// <summary>
/// 计算机专业领域文本预处理器：
/// 1. 合并 PDF/论文复制带来的硬换行与行尾连字符断词，同时保留代码块与段落边界；
/// 2. 识别驼峰/下划线代码标识符并生成可读拆词，提升机器翻译准确率；
/// 3. 自动判断中英占比以支持智能互译，并提供计算机专业术语提示与 AI System Prompt。
/// </summary>
public static partial class CsTextPreprocessor
{
    /// <summary>内置高频计算机专业术语快速参考（用于英文术语卡片补充及语境提示）。</summary>
    private static readonly Dictionary<string, string> CsGlossary = new(StringComparer.OrdinalIgnoreCase)
    {
        ["concurrency"] = "并发（逻辑上同时处理多任务，区别于 parallelism 并行）",
        ["parallelism"] = "并行（物理上多核同时执行）",
        ["deadlock"] = "死锁",
        ["race condition"] = "竞态条件 / 数据竞争",
        ["mutex"] = "互斥锁（Mutual Exclusion）",
        ["semaphore"] = "信号量",
        ["spinlock"] = "自旋锁",
        ["idempotent"] = "幂等的（多次执行结果与一次相同）",
        ["idempotency"] = "幂等性",
        ["throughput"] = "吞吐量",
        ["latency"] = "延迟 / 时延",
        ["serialization"] = "序列化",
        ["deserialization"] = "反序列化",
        ["marshaling"] = "编组 / 封送（跨进程或跨语言数据转换）",
        ["abstraction"] = "抽象",
        ["polymorphism"] = "多态",
        ["encapsulation"] = "封装",
        ["dependency injection"] = "依赖注入（DI）",
        ["middleware"] = "中间件",
        ["callback"] = "回调（函数）",
        ["closure"] = "闭包",
        ["coroutine"] = "协程",
        ["async"] = "异步",
        ["asynchronous"] = "异步的",
        ["synchronous"] = "同步的",
        ["blocking"] = "阻塞的",
        ["non-blocking"] = "非阻塞的",
        ["context switch"] = "上下文切换",
        ["memory leak"] = "内存泄漏",
        ["garbage collection"] = "垃圾回收（GC）",
        ["stack overflow"] = "栈溢出",
        ["heap"] = "堆（内存区域或堆数据结构）",
        ["pointer"] = "指针",
        ["reference"] = "引用",
        ["dereference"] = "解引用",
        ["immutable"] = "不可变的",
        ["deterministic"] = "确定性的",
        ["heuristic"] = "启发式的",
        ["backpropagation"] = "反向传播",
        ["gradient descent"] = "梯度下降",
        ["overfitting"] = "过拟合",
        ["underfitting"] = "欠拟合",
        ["embedding"] = "嵌入向量 / 词嵌入",
        ["attention mechanism"] = "注意力机制",
        ["quantization"] = "量化",
        ["fine-tuning"] = "微调",
        ["inference"] = "推理",
        ["interrupt"] = "中断",
        ["isr"] = "中断服务例程（Interrupt Service Routine）",
        ["dma"] = "直接内存访问（Direct Memory Access）",
        ["register"] = "寄存器",
        ["watchdog"] = "看门狗定时器",
        ["bootloader"] = "引导加载程序",
        ["firmware"] = "固件",
        ["baud rate"] = "波特率",
        ["pull-up"] = "上拉（电阻）",
        ["pull-down"] = "下拉（电阻）",
        ["sharding"] = "分片（数据库/分布式）",
        ["replication"] = "主从复制 / 副本同步",
        ["consensus"] = "共识算法（如 Raft / Paxos）",
        ["load balancing"] = "负载均衡",
        ["reverse proxy"] = "反向代理",
        ["containerization"] = "容器化",
        ["orchestration"] = "编排（如 Kubernetes）",
        ["pipeline"] = "流水线 / 管道",
        ["refactoring"] = "重构",
        ["deprecation"] = "弃用 / 过时标记",
        ["regression"] = "回归（测试/问题）",
        ["boilerplate"] = "样板代码",
        ["payload"] = "有效载荷 / 请求体数据",
        ["handshake"] = "握手（协议连接建立）",
        ["socket"] = "套接字",
        ["webhook"] = "网络钩子 / 事件回调",
        ["token"] = "令牌 / 词元（NLP/LLM）",
        ["schema"] = "模式 / 数据结构定义",
        ["transaction"] = "事务（数据库 ACID）",
        ["index"] = "索引",
        ["cache invalidation"] = "缓存失效",
        ["eventual consistency"] = "最终一致性",
    };

    /// <summary>计算机专业领域默认 AI System Prompt（参考 Pot OpenAI Prompt 结构并针对 CS 优化）。</summary>
    public static string BuildSystemPrompt(string targetLangDisplay, bool csDomainMode, string? customPrompt = null)
    {
        if (!string.IsNullOrWhiteSpace(customPrompt))
        {
            return customPrompt.Trim().Replace("$to", targetLangDisplay, StringComparison.Ordinal);
        }

        if (csDomainMode)
        {
            return $"""
                你是一名精通计算机科学、软件工程、系统架构、人工智能与嵌入式开发的专业技术翻译引擎。
                请将用户提供的文本精准、自然、专业地翻译为「{targetLangDisplay}」。
                严格遵循以下规则：
                1. 准确使用计算机领域标准中文/英文术语（如 concurrency→并发、parallelism→并行、throughput→吞吐量、latency→延迟、idempotent→幂等、race condition→竞态条件、deadlock→死锁、interrupt→中断、payload→有效载荷），避免生硬直译。
                2. 保留代码片段、命令行、文件路径、API 名称、类名、变量名、协议/缩写（如 HTTP、TCP、JSON、DMA、ISR、WPF、LLM）原样不译；必要时在首次出现的生僻缩写后用括号简注。
                3. 保留原有的 Markdown 格式、列表层级与段落结构。
                4. 仅输出翻译结果本身，不要附加解释、寒暄或多余引号。
                """;
        }

        return $"""
            You are a professional translation engine. Translate the user text into fluent, accurate, natural {targetLangDisplay} without machine-translation style.
            Output ONLY the translated text without explanations or extra quotes.
            """;
    }

    /// <summary>
    /// 预处理文本：清理 PDF/文档硬换行与行尾连字符断词，同时保护空行段落、Markdown 列表及代码缩进。
    /// </summary>
    public static string NormalizeText(string raw, bool mergeLineBreaks)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        string text = raw.Replace("\r\n", "\n").Replace("\r", "\n").Trim();
        if (!mergeLineBreaks || !text.Contains('\n'))
        {
            return text;
        }

        string[] lines = text.Split('\n');
        var sb = new StringBuilder(text.Length);
        bool inCodeFence = false;

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            string trimmed = line.Trim();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                inCodeFence = !inCodeFence;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(line);
                continue;
            }

            // 代码块内部或明显缩进的代码行，原样保留换行
            if (inCodeFence || line.StartsWith("    ", StringComparison.Ordinal) || line.StartsWith('\t'))
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(line);
                continue;
            }

            // 空行作为段落分隔保留
            if (string.IsNullOrEmpty(trimmed))
            {
                if (sb.Length > 0 && !sb.ToString().EndsWith("\n\n", StringComparison.Ordinal))
                {
                    sb.Append("\n\n");
                }
                continue;
            }

            // Markdown 标题、列表项、引用块另起一行
            bool isStructuralLine = trimmed.StartsWith("#", StringComparison.Ordinal)
                || trimmed.StartsWith("- ", StringComparison.Ordinal)
                || trimmed.StartsWith("* ", StringComparison.Ordinal)
                || trimmed.StartsWith("> ", StringComparison.Ordinal)
                || NumberedListRegex().IsMatch(trimmed);

            if (sb.Length == 0)
            {
                sb.Append(trimmed);
                continue;
            }

            char lastChar = sb[^1];
            if (lastChar == '\n' || isStructuralLine)
            {
                if (lastChar != '\n') sb.Append('\n');
                sb.Append(trimmed);
                continue;
            }

            // PDF 英文行尾连字符断词：如 "architec-\nture" → "architecture"
            if (lastChar == '-' && sb.Length >= 2 && char.IsLetter(sb[^2]) && char.IsLetter(trimmed[0]))
            {
                sb.Length -= 1;
                sb.Append(trimmed);
                continue;
            }

            // 中日韩字符之间直接拼接，拉丁字符之间补一个空格
            bool needSpace = !(IsCjk(lastChar) && IsCjk(trimmed[0]));
            if (needSpace) sb.Append(' ');
            sb.Append(trimmed);
        }

        return sb.ToString().Trim();
    }

    /// <summary>
    /// 检测输入是否为单个代码标识符（如 camelCase / PascalCase / snake_case / kebab-case），
    /// 若是则返回人类可读的拆词结果；否则返回 null。
    /// </summary>
    public static string? TrySplitCodeIdentifier(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        string trimmed = text.Trim();
        if (trimmed.Length < 3 || trimmed.Length > 96 || trimmed.Any(char.IsWhiteSpace))
        {
            return null;
        }

        if (!CodeIdentifierRegex().IsMatch(trimmed))
        {
            return null;
        }

        bool hasSeparator = trimmed.Contains('_') || trimmed.Contains('-');
        bool hasMixedCase = trimmed.Any(char.IsUpper) && trimmed.Any(char.IsLower);
        if (!hasSeparator && !hasMixedCase)
        {
            return null;
        }

        // 先按 _ 和 - 拆，再按驼峰边界拆（兼容 HTTPServer -> HTTP Server、getURLPath -> get URL Path）
        string spaced = trimmed.Replace('_', ' ').Replace('-', ' ');
        spaced = CamelBoundary1Regex().Replace(spaced, "$1 $2");
        spaced = CamelBoundary2Regex().Replace(spaced, "$1 $2");
        spaced = MultiSpaceRegex().Replace(spaced, " ").Trim();

        return string.Equals(spaced, trimmed, StringComparison.Ordinal) ? null : spaced;
    }

    /// <summary>判断文本是否为单个英文词或极短词组（适合触发 Bing 词典）。</summary>
    public static bool IsDictionaryCandidate(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();
        if (trimmed.Length > 48 || trimmed.Contains('\n')) return false;

        string[] words = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length is >= 1 and <= 3 && trimmed.Any(c => (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'));
    }

    /// <summary>
    /// 结合源语言与用户目标语言，智能决定实际请求的目标语言：
    /// 当源语言为 auto、目标语言为中文且原文主要是中文时，自动切换为英文（实现无缝中英互译）。
    /// </summary>
    public static string ResolveEffectiveTargetLanguage(string text, string sourceLang, string targetLang)
    {
        if (!string.Equals(sourceLang, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return targetLang;
        }

        bool targetIsChinese = targetLang.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        bool textIsMainlyChinese = IsMainlyChinese(text);

        if (targetIsChinese && textIsMainlyChinese)
        {
            return "en";
        }

        if (string.Equals(targetLang, "en", StringComparison.OrdinalIgnoreCase) && !textIsMainlyChinese && ContainsMostlyAsciiLetters(text))
        {
            return "zh-CN";
        }

        return targetLang;
    }

    /// <summary>查询文本中命中的内置计算机专业术语（最多返回 6 条），辅助阅读专业英文文档。</summary>
    public static List<(string Term, string Explanation)> FindCsTerms(string text)
    {
        var hits = new List<(string Term, string Explanation)>();
        if (string.IsNullOrWhiteSpace(text)) return hits;

        string trimmed = text.Trim();
        if (CsGlossary.TryGetValue(trimmed, out string? exact))
        {
            hits.Add((trimmed, exact));
            return hits;
        }

        foreach (var kv in CsGlossary)
        {
            if (hits.Count >= 6) break;
            if (text.Length < kv.Key.Length) continue;

            // 使用词边界匹配，避免把 "isr" 误匹配进 "register"
            if (Regex.IsMatch(text, $@"\b{Regex.Escape(kv.Key)}\b", RegexOptions.IgnoreCase))
            {
                hits.Add((kv.Key, kv.Value));
            }
        }

        return hits;
    }

    public static bool IsMainlyChinese(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        int cjk = 0;
        int latin = 0;
        foreach (char c in text)
        {
            if (IsCjk(c)) cjk++;
            else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) latin++;
        }
        int total = cjk + latin;
        return total > 0 && cjk >= 2 && (double)cjk / total >= 0.35;
    }

    private static bool ContainsMostlyAsciiLetters(string text)
    {
        int cjk = 0;
        int latin = 0;
        foreach (char c in text)
        {
            if (IsCjk(c)) cjk++;
            else if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z')) latin++;
        }
        return latin > 0 && cjk == 0;
    }

    private static bool IsCjk(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') ||
        (c >= '\u3400' && c <= '\u4DBF') ||
        (c >= '\u3040' && c <= '\u30FF');

    [GeneratedRegex(@"^\d+[\.\)]\s+")]
    private static partial Regex NumberedListRegex();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_\-]*$")]
    private static partial Regex CodeIdentifierRegex();

    [GeneratedRegex(@"([a-z0-9])([A-Z])")]
    private static partial Regex CamelBoundary1Regex();

    [GeneratedRegex(@"([A-Z]+)([A-Z][a-z])")]
    private static partial Regex CamelBoundary2Regex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiSpaceRegex();
}
