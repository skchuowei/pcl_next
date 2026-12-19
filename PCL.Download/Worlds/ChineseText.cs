using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PCL.Download.Worlds;

/// <summary>
/// 中文文本处理：只替换「连续汉字片段」，其余字符（命令关键字、JSON 结构、颜色代码）原样保留。
/// 这是「不误改命令」的核心保证。
/// </summary>
public static partial class ChineseText
{
    [GeneratedRegex(@"[\u3400-\u4DBF\u4E00-\u9FFF\uF900-\uFAFF]+")]
    private static partial Regex HanRun();

    private static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    public static bool ContainsHan(string? text) => !string.IsNullOrEmpty(text) && HanRun().IsMatch(text);

    public static int CountHanRuns(string? text) => string.IsNullOrEmpty(text) ? 0 : HanRun().Matches(text).Count;

    /// <summary>
    /// 这段文本里是否存在「朝目标字形可转换」的字。返回 false 表示它本来就是目标字形
    /// （例如存档里大半告示牌本来就是简体，却要转成简体），繁简互转时不该记成失败。
    /// </summary>
    public static bool HasConvertibleHan(string? text, bool toTraditional)
    {
        if (string.IsNullOrEmpty(text)) return false;
        // 词汇级差异（伺服器 → 服务器）在单字表里看不出来，先按短语表查一遍
        foreach (var (traditional, simplified) in ChineseConversionTable.Phrases)
        {
            var key = toTraditional ? simplified : traditional;
            if (text.Contains(key, StringComparison.Ordinal)) return true;
        }
        foreach (var ch in text)
        {
            var convertible = toTraditional
                ? ChineseConversionTable.TryGetSimplifiedToTraditional(ch, out _)
                : ChineseConversionTable.TryGetTraditionalToSimplified(ch, out _);
            if (convertible) return true;
        }
        return false;
    }

    public delegate Task<string?> TranslateSegment(string text, CancellationToken cancellationToken);

    /// <summary>逐段替换纯文本里的汉字片段。</summary>
    public static async Task<string> TranslatePlainAsync(string text, TranslateSegment translate, CancellationToken cancellationToken = default)
    {
        if (!ContainsHan(text)) return text;

        var matches = HanRun().Matches(text);
        var builder = new StringBuilder(text.Length);
        var last = 0;
        foreach (Match match in matches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            builder.Append(text, last, match.Index - last);
            var translated = await translate(match.Value, cancellationToken).ConfigureAwait(false);
            builder.Append(string.IsNullOrWhiteSpace(translated) ? match.Value : translated);
            last = match.Index + match.Length;
        }
        builder.Append(text, last, text.Length - last);
        return builder.ToString();
    }

    /// <summary>
    /// 处理 JSON 文本组件：只改字符串值里的汉字片段，结构、键名、<c>translate</c> 里的翻译键都不动。
    /// 解析失败时按纯文本兜底。
    /// </summary>
    public static async Task<string> TranslateJsonAsync(string json, TranslateSegment translate, CancellationToken cancellationToken = default)
    {
        if (!ContainsHan(json)) return json;

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return await TranslatePlainAsync(json, translate, cancellationToken).ConfigureAwait(false);
        }
        if (root is null) return json;

        var changed = await WalkAsync(root, translate, cancellationToken).ConfigureAwait(false);
        return changed ? root.ToJsonString(JsonWriteOptions) : json;
    }

    private static async Task<bool> WalkAsync(JsonNode node, TranslateSegment translate, CancellationToken cancellationToken)
    {
        var changed = false;
        switch (node)
        {
            case JsonObject obj:
                foreach (var key in obj.Select(pair => pair.Key).ToList())
                {
                    var child = obj[key];
                    if (child is null) continue;
                    if (child is JsonValue value && value.TryGetValue<string>(out var text))
                    {
                        var translated = await TranslatePlainAsync(text, translate, cancellationToken).ConfigureAwait(false);
                        if (!string.Equals(translated, text, StringComparison.Ordinal))
                        {
                            obj[key] = JsonValue.Create(translated);
                            changed = true;
                        }
                    }
                    else if (await WalkAsync(child, translate, cancellationToken).ConfigureAwait(false))
                    {
                        changed = true;
                    }
                }
                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    var child = array[i];
                    if (child is null) continue;
                    if (child is JsonValue value && value.TryGetValue<string>(out var text))
                    {
                        var translated = await TranslatePlainAsync(text, translate, cancellationToken).ConfigureAwait(false);
                        if (!string.Equals(translated, text, StringComparison.Ordinal))
                        {
                            array[i] = JsonValue.Create(translated);
                            changed = true;
                        }
                    }
                    else if (await WalkAsync(child, translate, cancellationToken).ConfigureAwait(false))
                    {
                        changed = true;
                    }
                }
                break;
        }
        return changed;
    }
}
