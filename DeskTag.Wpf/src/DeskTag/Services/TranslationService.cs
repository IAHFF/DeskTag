using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using DeskTag.Models;

namespace DeskTag.Services;

/// <summary>
/// 多引擎并发翻译服务（架构与接口协议参考 pot-app/pot-desktop 源码）：
/// - Bing 翻译（Edge JWT 免 Key 接口，国内直连稳定）
/// - Bing 词典（单词/短语音标与词性释义）
/// - Google 翻译（translate_a/single 免 Key 接口，支持自定义镜像）
/// - DeepL / DeepLX（免费 JSON-RPC 或自定义 DeepLX 节点）
/// - AI 大模型翻译（OpenAI 兼容接口 + SSE 逐字流式输出 + 计算机专业术语提示词）
/// </summary>
public sealed class TranslationService
{
    private const string EdgeUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36 Edg/124.0.0.0";

    private static readonly HttpClient Http = CreateHttpClient(TimeSpan.FromSeconds(25));
    // 大模型长文/本地 Ollama 推理耗时较长，独立使用 120 秒长超时防止流式翻译中途被截断
    private static readonly HttpClient AiHttp = CreateHttpClient(TimeSpan.FromSeconds(120));

    private static readonly SemaphoreSlim BingTokenLock = new(1, 1);
    private static string? _cachedBingToken;
    private static DateTime _bingTokenExpiresAtUtc = DateTime.MinValue;

    private static HttpClient CreateHttpClient(TimeSpan timeout)
    {
        var client = new HttpClient
        {
            Timeout = timeout,
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(EdgeUserAgent);
        return client;
    }

    /// <summary>获取当前配置下应参与本次翻译的引擎清单（按优先级排序）。</summary>
    public static List<(string EngineId, string EngineName)> GetActiveEngines(TranslatorSettings settings, string text)
    {
        var list = new List<(string, string)>();

        if (settings.EnableOpenAi && !string.IsNullOrWhiteSpace(settings.OpenAiBaseUrl) && !string.IsNullOrWhiteSpace(settings.OpenAiModel))
        {
            string label = settings.CsDomainMode
                ? $"AI 大模型 ({settings.OpenAiModel} · CS专业)"
                : $"AI 大模型 ({settings.OpenAiModel})";
            list.Add(("openai", label));
        }

        if (settings.EnableBing)
        {
            list.Add(("bing", "Bing 翻译"));
        }

        if (settings.EnableBingDict && CsTextPreprocessor.IsDictionaryCandidate(text))
        {
            list.Add(("bing_dict", "Bing 词典"));
        }

        if (settings.EnableGoogle)
        {
            list.Add(("google", "Google 翻译"));
        }

        if (settings.EnableDeepL)
        {
            string name = string.IsNullOrWhiteSpace(settings.DeepLXCustomUrl) ? "DeepL 翻译" : "DeepLX 翻译";
            list.Add(("deepl", name));
        }

        // 兜底：若用户关闭了全部引擎，仍保留 Bing 翻译以免白屏
        if (list.Count == 0)
        {
            list.Add(("bing", "Bing 翻译"));
        }

        return list;
    }

    /// <summary>执行指定引擎的翻译，支持流式增量回调（主要用于 OpenAI 兼容模型）。</summary>
    public async Task<TranslationEngineResult> TranslateWithEngineAsync(
        string engineId,
        string engineName,
        string text,
        string sourceLang,
        string targetLang,
        TranslatorSettings settings,
        Action<string>? onStreamUpdate = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            TranslationEngineResult res = engineId switch
            {
                "bing" => await TranslateBingAsync(text, sourceLang, targetLang, ct),
                "bing_dict" => await TranslateBingDictAsync(text, ct),
                "google" => await TranslateGoogleAsync(text, sourceLang, targetLang, settings.GoogleCustomUrl, ct),
                "deepl" => await TranslateDeepLAsync(text, sourceLang, targetLang, settings.DeepLXCustomUrl, ct),
                "openai" => await TranslateOpenAiAsync(text, targetLang, settings, onStreamUpdate, ct),
                _ => throw new NotSupportedException($"未知翻译引擎：{engineId}"),
            };

            sw.Stop();
            res.EngineId = engineId;
            res.EngineName = engineName;
            res.ElapsedMs = sw.ElapsedMilliseconds;
            return res;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new TranslationEngineResult
            {
                EngineId = engineId,
                EngineName = engineName,
                Success = false,
                ErrorMessage = ex.Message,
                ElapsedMs = sw.ElapsedMilliseconds,
            };
        }
    }

    #region 1. Bing 翻译（参考 pot-desktop src/services/translate/bing/index.jsx）

    private static async Task<string> GetBingAuthTokenAsync(CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(_cachedBingToken) && DateTime.UtcNow < _bingTokenExpiresAtUtc)
        {
            return _cachedBingToken;
        }

        await BingTokenLock.WaitAsync(ct);
        try
        {
            if (!string.IsNullOrEmpty(_cachedBingToken) && DateTime.UtcNow < _bingTokenExpiresAtUtc)
            {
                return _cachedBingToken;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, "https://edge.microsoft.com/translate/auth");
            using HttpResponseMessage resp = await Http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            string token = (await resp.Content.ReadAsStringAsync(ct)).Trim();
            if (string.IsNullOrEmpty(token))
            {
                throw new InvalidOperationException("未获取到 Bing Edge 翻译认证令牌");
            }

            _cachedBingToken = token;
            // Edge JWT 有效期约 10 分钟，提前 2 分钟刷新
            _bingTokenExpiresAtUtc = DateTime.UtcNow.AddMinutes(8);
            return token;
        }
        finally
        {
            BingTokenLock.Release();
        }
    }

    private static async Task<TranslationEngineResult> TranslateBingAsync(string text, string from, string to, CancellationToken ct)
    {
        string token = await GetBingAuthTokenAsync(ct);
        string fromCode = MapBingLang(from);
        string toCode = MapBingLang(to);

        string url = $"https://api-edge.cognitive.microsofttranslator.com/translate?from={Uri.EscapeDataString(fromCode)}&to={Uri.EscapeDataString(toCode)}&api-version=3.0&includeSentenceLength=true";
        string payload = JsonSerializer.Serialize(new[] { new { Text = text } });

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

        using HttpResponseMessage resp = await Http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            // Token 失效时自动刷新并重试一次
            _cachedBingToken = null;
            token = await GetBingAuthTokenAsync(ct);
            using var retryReq = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            retryReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using HttpResponseMessage retryResp = await Http.SendAsync(retryReq, ct);
            retryResp.EnsureSuccessStatusCode();
            return ParseBingTranslateResponse(await retryResp.Content.ReadAsStringAsync(ct));
        }

        resp.EnsureSuccessStatusCode();
        return ParseBingTranslateResponse(await resp.Content.ReadAsStringAsync(ct));
    }

    private static TranslationEngineResult ParseBingTranslateResponse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
        {
            JsonElement first = root[0];
            if (first.TryGetProperty("translations", out JsonElement translations) &&
                translations.ValueKind == JsonValueKind.Array &&
                translations.GetArrayLength() > 0)
            {
                string translated = translations[0].GetProperty("text").GetString()?.Trim() ?? string.Empty;
                return new TranslationEngineResult { Success = true, Text = translated };
            }
        }
        throw new InvalidOperationException("Bing 翻译返回格式异常");
    }

    private static string MapBingLang(string code) => code.ToLowerInvariant() switch
    {
        "auto" => string.Empty,
        "zh-cn" => "zh-Hans",
        "zh-tw" => "zh-Hant",
        "en" => "en",
        "ja" => "ja",
        "ko" => "ko",
        "fr" => "fr",
        "de" => "de",
        _ => code,
    };

    #endregion

    #region 2. Bing 词典（参考 pot-desktop src/services/translate/bing_dict/index.jsx）

    private static async Task<TranslationEngineResult> TranslateBingDictAsync(string text, CancellationToken ct)
    {
        string url = $"https://www.bing.com/api/v6/dictionarywords/search?q={Uri.EscapeDataString(text.Trim())}&appid=371E7B2AF0F9B84EC491D731DF90A55719C7D209&mkt=zh-cn&pname=bingdict";
        using HttpResponseMessage resp = await Http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(ct);

        using JsonDocument doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("value", out JsonElement values) ||
            values.ValueKind != JsonValueKind.Array ||
            values.GetArrayLength() == 0 ||
            !values[0].TryGetProperty("meaningGroups", out JsonElement groups) ||
            groups.GetArrayLength() == 0)
        {
            return new TranslationEngineResult
            {
                Success = false,
                ErrorMessage = $"词典未收录该词条：{text.Trim()}",
            };
        }

        var phonetics = new List<string>();
        var explanations = new List<string>();

        foreach (JsonElement group in groups.EnumerateArray())
        {
            string posName = string.Empty;
            string posDesc = string.Empty;
            if (group.TryGetProperty("partsOfSpeech", out JsonElement posArr) && posArr.GetArrayLength() > 0)
            {
                posName = posArr[0].TryGetProperty("name", out JsonElement n) ? n.GetString() ?? "" : "";
                posDesc = posArr[0].TryGetProperty("description", out JsonElement d) ? d.GetString() ?? "" : "";
            }

            string category = string.IsNullOrEmpty(posDesc) ? posName : posDesc;
            if (!group.TryGetProperty("meanings", out JsonElement meanings)) continue;

            if (category == "发音")
            {
                foreach (JsonElement m in meanings.EnumerateArray())
                {
                    string sym = ExtractBingDictFragments(m);
                    if (!string.IsNullOrWhiteSpace(sym))
                    {
                        phonetics.Add($"{posName} {sym}".Trim());
                    }
                }
            }
            else if (category is "快速释义" or "变形" or "网络释义")
            {
                var defs = new List<string>();
                foreach (JsonElement m in meanings.EnumerateArray())
                {
                    string def = ExtractBingDictFragments(m);
                    if (!string.IsNullOrWhiteSpace(def)) defs.Add(def);
                }
                if (defs.Count > 0)
                {
                    string prefix = string.IsNullOrEmpty(posName) ? category : posName;
                    explanations.Add($"[{prefix}] {string.Join("；", defs)}");
                }
            }
        }

        if (explanations.Count == 0)
        {
            return new TranslationEngineResult { Success = false, ErrorMessage = $"词典暂无「{text.Trim()}」的释义" };
        }

        return new TranslationEngineResult
        {
            Success = true,
            Phonetic = phonetics.Count > 0 ? string.Join("   ", phonetics) : null,
            Text = string.Join(Environment.NewLine, explanations),
        };
    }

    private static string ExtractBingDictFragments(JsonElement meaning)
    {
        if (!meaning.TryGetProperty("richDefinitions", out JsonElement richDefs) || richDefs.GetArrayLength() == 0)
        {
            return string.Empty;
        }
        var parts = new List<string>();
        foreach (JsonElement rd in richDefs.EnumerateArray())
        {
            if (!rd.TryGetProperty("fragments", out JsonElement frags)) continue;
            var sb = new StringBuilder();
            foreach (JsonElement f in frags.EnumerateArray())
            {
                if (f.TryGetProperty("text", out JsonElement t))
                {
                    sb.Append(t.GetString());
                }
            }
            string s = sb.ToString().Trim();
            if (!string.IsNullOrEmpty(s)) parts.Add(s);
        }
        return string.Join(" ", parts);
    }

    #endregion

    #region 3. Google 翻译（参考 pot-desktop src/services/translate/google/index.jsx）

    private static async Task<TranslationEngineResult> TranslateGoogleAsync(
        string text, string from, string to, string? customUrl, CancellationToken ct)
    {
        string baseUrl = string.IsNullOrWhiteSpace(customUrl) ? "https://translate.google.com" : customUrl.Trim().TrimEnd('/');
        if (!baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            baseUrl = "https://" + baseUrl;
        }

        string url = $"{baseUrl}/translate_a/single?client=gtx&dt=t&dt=bd&dt=rm&sl={Uri.EscapeDataString(from)}&tl={Uri.EscapeDataString(to)}&hl={Uri.EscapeDataString(to)}&ie=UTF-8&oe=UTF-8&q={Uri.EscapeDataString(text)}";

        using HttpResponseMessage resp = await Http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        string json = await resp.Content.ReadAsStringAsync(ct);

        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        var sb = new StringBuilder();
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 && root[0].ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement seg in root[0].EnumerateArray())
            {
                if (seg.ValueKind == JsonValueKind.Array && seg.GetArrayLength() > 0 && seg[0].ValueKind == JsonValueKind.String)
                {
                    sb.Append(seg[0].GetString());
                }
            }
        }

        // 若包含词典多词性释义（root[1]），追加在译文下方
        if (root.GetArrayLength() > 1 && root[1].ValueKind == JsonValueKind.Array)
        {
            var dictLines = new List<string>();
            foreach (JsonElement posEntry in root[1].EnumerateArray())
            {
                if (posEntry.ValueKind != JsonValueKind.Array || posEntry.GetArrayLength() < 2) continue;
                string pos = posEntry[0].GetString() ?? string.Empty;
                if (posEntry[1].ValueKind == JsonValueKind.Array)
                {
                    var words = posEntry[1].EnumerateArray()
                        .Take(6)
                        .Select(w => w.GetString())
                        .Where(s => !string.IsNullOrWhiteSpace(s));
                    string joined = string.Join("、", words);
                    if (!string.IsNullOrEmpty(joined))
                    {
                        dictLines.Add($"[{pos}] {joined}");
                    }
                }
            }
            if (dictLines.Count > 0)
            {
                sb.AppendLine();
                sb.Append(string.Join(Environment.NewLine, dictLines));
            }
        }

        string result = sb.ToString().Trim();
        if (string.IsNullOrEmpty(result))
        {
            throw new InvalidOperationException("Google 翻译未返回有效译文");
        }

        return new TranslationEngineResult { Success = true, Text = result };
    }

    #endregion

    #region 4. DeepL / DeepLX（参考 pot-desktop src/services/translate/deepl/index.jsx）

    private static async Task<TranslationEngineResult> TranslateDeepLAsync(
        string text, string from, string to, string? deepLxCustomUrl, CancellationToken ct)
    {
        string targetCode = MapDeepLLang(to);
        string sourceCode = string.Equals(from, "auto", StringComparison.OrdinalIgnoreCase) ? "auto" : MapDeepLLang(from);

        if (!string.IsNullOrWhiteSpace(deepLxCustomUrl))
        {
            string url = deepLxCustomUrl.Trim();
            string payload = JsonSerializer.Serialize(new
            {
                text,
                source_lang = sourceCode == "auto" ? "auto" : sourceCode.ToUpperInvariant(),
                target_lang = targetCode.ToUpperInvariant(),
            });
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json"),
            };
            using HttpResponseMessage resp = await Http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
            using JsonDocument doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("data", out JsonElement dataEl) && dataEl.ValueKind == JsonValueKind.String)
            {
                return new TranslationEngineResult { Success = true, Text = dataEl.GetString()?.Trim() ?? string.Empty };
            }
            throw new InvalidOperationException("DeepLX 返回格式异常");
        }

        // Pot 源码中的 DeepL 免费 JSON-RPC 协议
        long rand = Random.Shared.NextInt64(8300000, 8399998) * 1000;
        int iCount = text.Count(c => c == 'i') + 1;
        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long timestamp = nowMs - (nowMs % iCount) + iCount;

        var rpcObj = new
        {
            jsonrpc = "2.0",
            method = "LMT_handle_texts",
            @params = new
            {
                splitting = "newlines",
                lang = new
                {
                    source_lang_user_selected = sourceCode == "auto" ? "auto" : sourceCode.ToUpperInvariant(),
                    target_lang = targetCode.ToUpperInvariant(),
                },
                texts = new[] { new { text, requestAlternatives = 1 } },
                timestamp,
            },
            id = rand,
        };

        string bodyStr = JsonSerializer.Serialize(rpcObj);
        bodyStr = ((rand + 5) % 29 == 0 || (rand + 3) % 13 == 0)
            ? bodyStr.Replace("\"method\":\"", "\"method\" : \"", StringComparison.Ordinal)
            : bodyStr.Replace("\"method\":\"", "\"method\": \"", StringComparison.Ordinal);

        using var freeReq = new HttpRequestMessage(HttpMethod.Post, "https://www2.deepl.com/jsonrpc")
        {
            Content = new StringContent(bodyStr, Encoding.UTF8, "application/json"),
        };
        using HttpResponseMessage freeResp = await Http.SendAsync(freeReq, ct);
        if ((int)freeResp.StatusCode == 429)
        {
            throw new InvalidOperationException("DeepL 免费接口当前触发限流 (429)，可在设置中填写 DeepLX 接口地址");
        }
        freeResp.EnsureSuccessStatusCode();

        using JsonDocument freeDoc = JsonDocument.Parse(await freeResp.Content.ReadAsStringAsync(ct));
        if (freeDoc.RootElement.TryGetProperty("result", out JsonElement resEl) &&
            resEl.TryGetProperty("texts", out JsonElement textsEl) &&
            textsEl.GetArrayLength() > 0)
        {
            string translated = textsEl[0].GetProperty("text").GetString()?.Trim() ?? string.Empty;
            return new TranslationEngineResult { Success = true, Text = translated };
        }
        throw new InvalidOperationException("DeepL 未返回有效译文");
    }

    private static string MapDeepLLang(string code) => code.ToLowerInvariant() switch
    {
        "zh-cn" or "zh-tw" => "ZH",
        "en" => "EN",
        "ja" => "JA",
        "ko" => "KO",
        "fr" => "FR",
        "de" => "DE",
        _ => code.Length >= 2 ? code[..2].ToUpperInvariant() : "EN",
    };

    #endregion

    #region 5. OpenAI 兼容大模型翻译（参考 pot-desktop src/services/translate/openai/index.jsx，支持 SSE 流式）

    /// <summary>规范化 OpenAI 兼容接口地址，自动补全 /v1/chat/completions。</summary>
    public static string NormalizeOpenAiEndpoint(string baseUrl)
    {
        string raw = baseUrl.Trim();
        if (!raw.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
            !raw.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            raw = "https://" + raw;
        }

        string trimmed = raw.TrimEnd('/');
        if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }
        if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed + "/chat/completions";
        }
        return trimmed + "/v1/chat/completions";
    }

    private static async Task<TranslationEngineResult> TranslateOpenAiAsync(
        string text,
        string targetLang,
        TranslatorSettings settings,
        Action<string>? onStreamUpdate,
        CancellationToken ct)
    {
        string endpoint = NormalizeOpenAiEndpoint(settings.OpenAiBaseUrl);
        string targetDisplay = TranslatorSettings.SupportedTargetLanguages
            .FirstOrDefault(l => string.Equals(l.Code, targetLang, StringComparison.OrdinalIgnoreCase))
            ?.DisplayName ?? targetLang;

        string systemPrompt = CsTextPreprocessor.BuildSystemPrompt(
            targetDisplay,
            settings.CsDomainMode,
            settings.OpenAiCustomPrompt);

        bool useStream = settings.OpenAiStream && onStreamUpdate is not null;

        var requestBody = new
        {
            model = settings.OpenAiModel.Trim(),
            temperature = 0.1,
            stream = useStream,
            messages = new[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = $"Translate into {targetDisplay}:\n\"\"\"\n{text}\n\"\"\"" },
            },
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json"),
        };

        if (!string.IsNullOrWhiteSpace(settings.OpenAiApiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.OpenAiApiKey.Trim());
        }

        using HttpResponseMessage resp = await AiHttp.SendAsync(
            req,
            useStream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
            ct);

        if (!resp.IsSuccessStatusCode)
        {
            string errBody = await resp.Content.ReadAsStringAsync(ct);
            string snippet = errBody.Length > 220 ? errBody[..220] + "..." : errBody;
            throw new InvalidOperationException($"HTTP {(int)resp.StatusCode}：{snippet}");
        }

        if (useStream)
        {
            var sb = new StringBuilder();
            // 对高频 SSE token 做 50ms 节流刷新，避免高速模型（200 tok/s）阻塞 WPF UI 线程调度
            var throttleSw = Stopwatch.StartNew();
            long lastEmitMs = -100;
            bool hasPendingEmit = false;

            using Stream stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (!reader.EndOfStream)
            {
                ct.ThrowIfCancellationRequested();
                string? line = await reader.ReadLineAsync(ct);
                if (string.IsNullOrWhiteSpace(line) || !line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string data = line[5..].Trim();
                if (data == "[DONE]") break;

                try
                {
                    using JsonDocument chunk = JsonDocument.Parse(data);
                    if (chunk.RootElement.TryGetProperty("choices", out JsonElement choices) &&
                        choices.GetArrayLength() > 0 &&
                        choices[0].TryGetProperty("delta", out JsonElement delta) &&
                        delta.TryGetProperty("content", out JsonElement contentEl) &&
                        contentEl.ValueKind == JsonValueKind.String)
                    {
                        string piece = contentEl.GetString() ?? string.Empty;
                        if (piece.Length > 0)
                        {
                            sb.Append(piece);
                            hasPendingEmit = true;
                            long nowMs = throttleSw.ElapsedMilliseconds;
                            if (nowMs - lastEmitMs >= 50)
                            {
                                lastEmitMs = nowMs;
                                hasPendingEmit = false;
                                onStreamUpdate?.Invoke(sb.ToString());
                            }
                        }
                    }
                }
                catch (JsonException)
                {
                    // 忽略非标准心跳分片
                }
            }

            if (hasPendingEmit && sb.Length > 0)
            {
                onStreamUpdate?.Invoke(sb.ToString());
            }

            return new TranslationEngineResult
            {
                Success = true,
                Text = sb.ToString().Trim(),
            };
        }
        else
        {
            string json = await resp.Content.ReadAsStringAsync(ct);
            using JsonDocument doc = JsonDocument.Parse(json);
            string content = doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString()?.Trim() ?? string.Empty;

            return new TranslationEngineResult
            {
                Success = true,
                Text = content,
            };
        }
    }

    #endregion
}
