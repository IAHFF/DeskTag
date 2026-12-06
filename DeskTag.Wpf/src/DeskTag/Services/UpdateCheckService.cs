using System.Net.Http;
using System.Reflection;
using System.Text.Json;

namespace DeskTag.Services;

public sealed record UpdateCheckResult(
    bool Success,
    bool HasUpdate,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string ReleaseNotes,
    string Message);

/// <summary>
/// GitHub Releases 一键检查更新服务：查询指定仓库最新 Release 并对比当前版本号。
/// </summary>
public static class UpdateCheckService
{
    /// <summary>默认官方 GitHub Releases 仓库地址。</summary>
    public const string DefaultRepoSlug = "IAHFF/DeskTag";

    private static readonly HttpClient Client = new()
    {
        Timeout = TimeSpan.FromSeconds(8),
    };

    static UpdateCheckService()
    {
        Client.DefaultRequestHeaders.UserAgent.ParseAdd("DeskTag-Updater/3.0");
        Client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    }

    public static string GetCurrentVersionString()
    {
        Version? v = Assembly.GetExecutingAssembly().GetName().Version;
        return v is null ? "3.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    public static async Task<UpdateCheckResult> CheckGitHubReleaseAsync(string repoSlug, CancellationToken cancellationToken = default)
    {
        string current = GetCurrentVersionString();
        string cleanSlug = repoSlug.Trim().Trim('/');
        if (string.IsNullOrWhiteSpace(cleanSlug) || !cleanSlug.Contains('/'))
        {
            return new UpdateCheckResult(
                Success: false,
                HasUpdate: false,
                CurrentVersion: current,
                LatestVersion: current,
                ReleaseUrl: string.Empty,
                ReleaseNotes: string.Empty,
                Message: "请先填写有效的 GitHub 仓库地址（格式：用户名/仓库名，例如 yourname/DeskTag）。");
        }

        string apiUrl = $"https://api.github.com/repos/{cleanSlug}/releases/latest";
        try
        {
            using HttpResponseMessage resp = await Client.GetAsync(apiUrl, cancellationToken).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    false, false, current, current, string.Empty, string.Empty,
                    $"检查更新失败（HTTP {(int)resp.StatusCode}），请确认仓库已发布 Release 且网络畅通。");
            }

            string json = await resp.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return ParseReleaseJson(json, current);
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult(
                false, false, current, current, string.Empty, string.Empty,
                $"连接 GitHub 失败：{ex.Message}");
        }
    }

    /// <summary>解析 GitHub Release JSON 并与当前版本进行语义化比较（便于单元测试验证）。</summary>
    public static UpdateCheckResult ParseReleaseJson(string json, string currentVersion)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;

        string tagName = root.TryGetProperty("tag_name", out JsonElement tagEl)
            ? (tagEl.GetString() ?? string.Empty).Trim()
            : string.Empty;
        string htmlUrl = root.TryGetProperty("html_url", out JsonElement urlEl)
            ? (urlEl.GetString() ?? string.Empty).Trim()
            : string.Empty;
        string body = root.TryGetProperty("body", out JsonElement bodyEl)
            ? (bodyEl.GetString() ?? string.Empty).Trim()
            : string.Empty;

        string normalizedLatest = tagName.TrimStart('v', 'V');
        bool hasUpdate = CompareVersions(normalizedLatest, currentVersion) > 0;
        string msg = hasUpdate
            ? $"发现新版本 v{normalizedLatest}（当前 v{currentVersion}）"
            : $"当前已是最新版本（v{currentVersion}）";

        return new UpdateCheckResult(true, hasUpdate, currentVersion, normalizedLatest, htmlUrl, body, msg);
    }

    public static int CompareVersions(string v1, string v2)
    {
        if (Version.TryParse(NormalizeToThreeParts(v1), out Version? parsed1) &&
            Version.TryParse(NormalizeToThreeParts(v2), out Version? parsed2))
        {
            return parsed1.CompareTo(parsed2);
        }
        return string.Compare(v1, v2, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeToThreeParts(string raw)
    {
        string core = raw.Split('-', '+')[0].Trim();
        string[] parts = core.Split('.', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            1 => $"{parts[0]}.0.0",
            2 => $"{parts[0]}.{parts[1]}.0",
            _ => string.Join(".", parts.Take(3)),
        };
    }
}
