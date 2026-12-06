using System.Runtime.InteropServices;
using System.Text;

namespace DeskTag.Services;

/// <summary>
/// 零第三方依赖中文拼音首字母与多关键词检索辅助工具：
/// 通过 Windows 原生 GBK/GB2312 (CP936) 码表提取常用汉字拼音首字母，
/// 支持空格多词组合与拼音首字母模糊匹配（如输入 "gz fp" 命中 "工作 / 发票.pdf"）。
/// </summary>
public static class PinyinHelper
{
    private const uint CodePageGbk = 936;

    // GB2312 一级汉字（3755 个最常用汉字）23 个拼音首字母区间起点（无 i/u/v 声母）
    private static readonly (int MinCode, char Letter)[] Gb2312InitialTable =
    {
        (0xB0A1, 'a'), (0xB0C5, 'b'), (0xB2C1, 'c'), (0xB4EE, 'd'),
        (0xB6EA, 'e'), (0xB7A2, 'f'), (0xB8C1, 'g'), (0xB9FE, 'h'),
        (0xBBF7, 'j'), (0xBFA6, 'k'), (0xC0AC, 'l'), (0xC2E8, 'm'),
        (0xC4C3, 'n'), (0xC5B6, 'o'), (0xC5BE, 'p'), (0xC6DA, 'q'),
        (0xC8BB, 'r'), (0xC8F6, 's'), (0xCBFA, 't'), (0xCDDA, 'w'),
        (0xCEF4, 'x'), (0xD1B9, 'y'), (0xD4D1, 'z'),
    };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int WideCharToMultiByte(
        uint codePage,
        uint dwFlags,
        string lpWideCharStr,
        int cchWideChar,
        byte[]? lpMultiByteStr,
        int cbMultiByte,
        IntPtr lpDefaultChar,
        IntPtr lpUsedDefaultChar);

    /// <summary>提取字符串的拼音首字母串（ASCII 字母数字保留小写，中文转声母首字母）。</summary>
    public static string GetInitials(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        int byteCount = WideCharToMultiByte(CodePageGbk, 0, text, text.Length, null, 0, IntPtr.Zero, IntPtr.Zero);
        if (byteCount <= 0) return text.ToLowerInvariant();

        byte[] bytes = new byte[byteCount];
        WideCharToMultiByte(CodePageGbk, 0, text, text.Length, bytes, byteCount, IntPtr.Zero, IntPtr.Zero);

        var sb = new StringBuilder(text.Length);
        int i = 0;
        while (i < bytes.Length)
        {
            byte b1 = bytes[i];
            if (b1 < 0x80)
            {
                char c = (char)b1;
                if (char.IsLetterOrDigit(c) || c == '#' || c == '.')
                {
                    sb.Append(char.ToLowerInvariant(c));
                }
                i++;
            }
            else if (i + 1 < bytes.Length)
            {
                byte b2 = bytes[i + 1];
                int code = (b1 << 8) | b2;
                char initial = LookupGb2312Initial(code);
                if (initial != '\0')
                {
                    sb.Append(initial);
                }
                i += 2;
            }
            else
            {
                i++;
            }
        }
        return sb.ToString();
    }

    private static char LookupGb2312Initial(int code)
    {
        if (code < 0xB0A1 || code > 0xD7F9) return '\0';
        for (int i = Gb2312InitialTable.Length - 1; i >= 0; i--)
        {
            if (code >= Gb2312InitialTable[i].MinCode)
            {
                return Gb2312InitialTable[i].Letter;
            }
        }
        return '\0';
    }

    /// <summary>
    /// 空格分隔多关键词联合匹配（支持原文包含匹配或中文拼音首字母包含匹配）。
    /// 所有词元均命中任意字段时返回 true。
    /// </summary>
    public static bool MatchesMultiKeyword(string query, params string?[] fields)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;

        string[] tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return true;

        // 仅在存在纯字母/数字查询词时才计算拼音首字母，避免纯中文搜索的额外转换
        bool needPinyin = tokens.Any(IsAsciiToken);
        string[]? initialsCache = null;

        foreach (string token in tokens)
        {
            bool matched = false;
            foreach (string? field in fields)
            {
                if (!string.IsNullOrEmpty(field) && field.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                    break;
                }
            }

            if (!matched && needPinyin && IsAsciiToken(token))
            {
                initialsCache ??= fields.Select(GetInitials).ToArray();
                string cleanToken = token.TrimStart('#').ToLowerInvariant();
                if (!string.IsNullOrEmpty(cleanToken))
                {
                    foreach (string init in initialsCache)
                    {
                        if (init.Contains(cleanToken, StringComparison.Ordinal))
                        {
                            matched = true;
                            break;
                        }
                    }
                }
            }

            if (!matched) return false;
        }

        return true;
    }

    private static bool IsAsciiToken(string token)
    {
        foreach (char c in token)
        {
            if (c >= 0x80) return false;
        }
        return true;
    }
}
