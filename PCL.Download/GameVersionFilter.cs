using System.Text;
using System.Text.RegularExpressions;

namespace PCL.Download;

/// <summary>
/// 资源搜索里「MC 版本筛选框」的输入清洗与校验。
/// <para/>
/// 版本框允许手输，用户常从聊天、攻略里整段粘贴，容易带上全角标点、Markdown 星号，
/// 或把小数点打成逗号（如 <c>1,.18.2</c>）。Modrinth 的 <c>versions</c> facet 是精确匹配，
/// 脏版本号**不会报错**而是返回 0 命中，页面只显示「没有搜索结果」，很难看出是筛选框的问题。
/// 这里统一做规范化；规范化后仍不像版本号时由调用方给出明确提示，而不是发起必然 0 结果的请求。
/// </summary>
public static class GameVersionFilter
{
    // 允许的 MC 版本写法：
    // - 正式版：1.18.2、1.20、26.2
    // - 快照：24w14a、12w01a
    // - 预发布 / 候选：1.21.5-pre1、1.21.5-rc1
    // - 旧式 alpha / beta：a1.2.6、b1.7.3
    private static readonly Regex ValidPattern = new(
        @"^(?:[0-9a-z]+(?:[.\-][0-9a-z]+)+|[0-9]+w[0-9]+[a-z])$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 把用户输入的版本文本清洗成可用于筛选的版本号；空白或清洗后为空时返回 null（表示不筛选）。
    /// <para/>
    /// 处理：全角转半角（NFKC）、去首尾空白、转小写、逗号/顿号/句号等误输入统一成小数点、
    /// 去掉中间空格、合并重复小数点、裁掉首尾多余的点。
    /// 例：<c>1,.18.2</c> → <c>1.18.2</c>；<c>1..20..1</c> → <c>1.20.1</c>；<c> 1.20.1 </c> → <c>1.20.1</c>。
    /// </summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = raw.Normalize(NormalizationForm.FormKC).Trim().ToLowerInvariant();
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            switch (ch)
            {
                case ',' or '，' or '、' or '。' or '．':
                    sb.Append('.');
                    break;
                case ' ' or '\t' or '\r' or '\n':
                    break; // 版本号中间不会带空格（"1.18.2 " 这类尾部空格已在 Trim 处理）
                default:
                    sb.Append(ch);
                    break;
            }
        }
        var normalized = sb.ToString();
        while (normalized.Contains("..", StringComparison.Ordinal))
            normalized = normalized.Replace("..", ".", StringComparison.Ordinal);
        normalized = normalized.Trim('.');
        return normalized.Length == 0 ? null : normalized;
    }

    /// <summary>
    /// 清洗后的版本号是否像合法的 Minecraft 版本号（用于拦截"必然 0 结果"的脏输入）。
    /// </summary>
    public static bool IsValid(string? normalizedVersion)
        => !string.IsNullOrEmpty(normalizedVersion) && ValidPattern.IsMatch(normalizedVersion);
}