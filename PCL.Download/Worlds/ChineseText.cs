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

    private static bool IsHan(char ch)
        => ch is >= '\u3400' and <= '\u4DBF'
            or >= '\u4E00' and <= '\u9FFF'
            or >= '\uF900' and <= '\uFAFF';

    /// <summary>
    /// 读取从 <paramref name="index"/> 开始的「若干层反斜杠 + uXXXX」Unicode 转义
    /// （数据包命令里的书页 JSON 常被 SNBT 再套一层写成 <c>\\u56de</c>）。
    /// <paramref name="length"/> 包含全部反斜杠；<c>length - 5</c> 即反斜杠层数。
    /// </summary>
    private static bool TryReadUnicodeEscape(string text, int index, out char ch, out int length)
    {
        ch = '\0';
        length = 0;
        if (index >= text.Length || text[index] != '\\') return false;
        var cursor = index;
        while (cursor < text.Length && text[cursor] == '\\') cursor++;
        if (cursor + 5 > text.Length || text[cursor] != 'u') return false;

        var value = 0;
        for (var i = 1; i <= 4; i++)
        {
            var c = text[cursor + i];
            var digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'f' => c - 'a' + 10,
                >= 'A' and <= 'F' => c - 'A' + 10,
                _ => -1
            };
            if (digit < 0) return false;
            value = (value << 4) | digit;
        }

        ch = (char)value;
        length = cursor + 5 - index;
        return true;
    }

    /// <summary>把 <c>\uXXXX</c>（含多层反斜杠）解码成实际字符；非法转义原样保留。</summary>
    private static string DecodeUnicodeEscapes(string text)
    {
        if (!text.Contains('\\')) return text;
        var builder = new StringBuilder(text.Length);
        var index = 0;
        while (index < text.Length)
        {
            if (TryReadUnicodeEscape(text, index, out var ch, out var length))
            {
                builder.Append(ch);
                index += length;
            }
            else
            {
                builder.Append(text[index++]);
            }
        }
        return builder.ToString();
    }

    /// <summary>在含 Unicode 转义的上下文里输出译文：安全 ASCII 原样保留，其余按原反斜杠层数转义。</summary>
    private static string EscapeUnicodeContext(string text, string backslashPrefix)
    {
        var builder = new StringBuilder(text.Length * (backslashPrefix.Length + 5));
        foreach (var ch in text)
        {
            if (ch is >= ' ' and <= '~' && ch is not ('"' or '\'' or '\\'))
            {
                builder.Append(ch);
            }
            else
            {
                builder.Append(backslashPrefix).Append('u')
                    .Append(((int)ch).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
            }
        }
        return builder.ToString();
    }

    public static bool ContainsHan(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (HanRun().IsMatch(text)) return true;
        // 数据包命令 / JSON 文本组件里常用 \uXXXX 写汉字，原文里看不到汉字字形，但同样是可翻译文本
        for (var index = 0; index < text.Length;)
        {
            if (TryReadUnicodeEscape(text, index, out var ch, out var length))
            {
                if (IsHan(ch)) return true;
                index += length;
            }
            else
            {
                index++;
            }
        }
        return false;
    }

    public static int CountHanRuns(string? text) => string.IsNullOrEmpty(text) ? 0 : HanRun().Matches(text).Count;

    /// <summary>
    /// 这段文本里是否存在「朝目标字形可转换」的字。返回 false 表示它本来就是目标字形
    /// （例如存档里大半告示牌本来就是简体，却要转成简体），繁简互转时不该记成失败。
    /// </summary>
    public static bool HasConvertibleHan(string? text, bool toTraditional)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var decoded = DecodeUnicodeEscapes(text);
        // 词汇级差异（伺服器 → 服务器）在单字表里看不出来，先按短语表查一遍
        foreach (var (traditional, simplified) in ChineseConversionTable.Phrases)
        {
            var key = toTraditional ? simplified : traditional;
            if (decoded.Contains(key, StringComparison.Ordinal)) return true;
        }
        foreach (var ch in decoded)
        {
            var convertible = toTraditional
                ? ChineseConversionTable.TryGetSimplifiedToTraditional(ch, out _)
                : ChineseConversionTable.TryGetTraditionalToSimplified(ch, out _);
            if (convertible) return true;
        }
        return false;
    }

    public delegate Task<string?> TranslateSegment(string text, CancellationToken cancellationToken);

    /// <summary>逐段替换纯文本里的汉字片段（含 \uXXXX 转义写法，输出保持原来的反斜杠层数）。</summary>
    public static async Task<string> TranslatePlainAsync(string text, TranslateSegment translate, CancellationToken cancellationToken = default)
    {
        if (!ContainsHan(text)) return text;

        var builder = new StringBuilder(text.Length);
        var index = 0;
        while (index < text.Length)
        {
            var escaped = false;
            string? escapePrefix = null;
            var segment = new StringBuilder();
            while (index < text.Length)
            {
                if (TryReadUnicodeEscape(text, index, out var decoded, out var length) && IsHan(decoded))
                {
                    escaped = true;
                    escapePrefix ??= text.Substring(index, length - 5);
                    segment.Append(decoded);
                    index += length;
                }
                else if (IsHan(text[index]))
                {
                    segment.Append(text[index]);
                    index++;
                }
                else
                {
                    break;
                }
            }

            if (segment.Length == 0)
            {
                builder.Append(text[index++]);
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var source = segment.ToString();
            var translated = await translate(source, cancellationToken).ConfigureAwait(false);
            var output = string.IsNullOrWhiteSpace(translated) ? source : translated!;
            builder.Append(escaped ? EscapeUnicodeContext(output, escapePrefix!) : output);
        }
        return builder.ToString();
    }

    /// <summary>
    /// 处理命令类文本（.mcfunction 整文件、命令方块里的命令）：只翻译双引号 / 单引号字符串里的汉字片段、
    /// 以 <c>#</c> 开头的注释行以及 <c>say</c> / <c>me</c> 的原文参数；引号外的标识符
    /// （函数名、计分项、标签、目标选择器参数等）一律原样保留，避免把命令改坏。
    /// </summary>
    public static async Task<string> TranslateCommandTextAsync(string text, TranslateSegment translate, CancellationToken cancellationToken = default)
    {
        if (!ContainsHan(text)) return text;
        var builder = new StringBuilder(text.Length);
        var start = 0;
        while (start < text.Length)
        {
            var end = text.IndexOf('\n', start);
            if (end < 0) end = text.Length;
            var line = text.Substring(start, end - start);
            builder.Append(await TranslateCommandLineAsync(line, translate, cancellationToken).ConfigureAwait(false));
            if (end < text.Length) builder.Append('\n');
            start = end + 1;
        }
        return builder.ToString();
    }

    private static async Task<string> TranslateCommandLineAsync(string line, TranslateSegment translate, CancellationToken cancellationToken)
    {
        if (!ContainsHan(line)) return line;
        var first = 0;
        while (first < line.Length && char.IsWhiteSpace(line[first])) first++;
        if (first < line.Length && line[first] == '#')
            return await TranslatePlainAsync(line, translate, cancellationToken).ConfigureAwait(false);
        if (IsBareTextCommand(line, first))
            return await TranslatePlainAsync(line, translate, cancellationToken).ConfigureAwait(false);

        var builder = new StringBuilder(line.Length);
        var index = 0;
        while (index < line.Length)
        {
            var ch = line[index];
            if (ch != '"' && ch != '\'')
            {
                builder.Append(ch);
                index++;
                continue;
            }
            var quote = ch;
            var begin = index++;
            while (index < line.Length)
            {
                if (line[index] == '\\' && index + 1 < line.Length)
                {
                    index += 2;
                    continue;
                }
                if (line[index] == quote)
                {
                    index++;
                    break;
                }
                index++;
            }
            var segment = line.Substring(begin, index - begin);
            if (LooksLikeCommandValue(segment))
            {
                builder.Append(segment);
                continue;
            }
            builder.Append(await TranslatePlainAsync(segment, translate, cancellationToken).ConfigureAwait(false));
        }
        return builder.ToString();
    }

    /// <summary>引号里的内容若以 <c>/</c> 开头（如 clickEvent 的 <c>/function</c>），是命令而非显示文字，原样保留。</summary>
    private static bool LooksLikeCommandValue(string quoted)
    {
        var start = 1;
        while (start < quoted.Length && char.IsWhiteSpace(quoted[start])) start++;
        return start < quoted.Length && quoted[start] == '/';
    }

    private static bool IsBareTextCommand(string line, int start)
    {
        foreach (var command in new[] { "say", "me" })
        {
            if (start + command.Length > line.Length) continue;
            if (string.CompareOrdinal(line, start, command, 0, command.Length) != 0) continue;
            return start + command.Length == line.Length || char.IsWhiteSpace(line[start + command.Length]);
        }
        return false;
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
                    // 输入提示（shift 点击插入的文字）不是显示内容，原样保留
                    if (key is "insertion") continue;
                    if (key is "clickEvent" && child is JsonObject clickEvent)
                    {
                        if (await WalkClickEventAsync(clickEvent, translate, cancellationToken).ConfigureAwait(false))
                            changed = true;
                        continue;
                    }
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

    /// <summary>
    /// 点击事件里的 <c>value</c> 通常是命令（/function、/scoreboard 等），其中的标识符不能动；
    /// 但有的告示牌把整段 <c>/tellraw</c> 文本组件塞进点击事件里当公告，这种内嵌文本要翻译。
    /// 只翻译含 <c>"text"</c> / <c>"extra"</c> 文本组件的命令字符串，其余命令原样保留。
    /// </summary>
    private static async Task<bool> WalkClickEventAsync(JsonObject clickEvent, TranslateSegment translate, CancellationToken cancellationToken)
    {
        var changed = false;
        foreach (var key in clickEvent.Select(pair => pair.Key).ToList())
        {
            var child = clickEvent[key];
            if (child is null) continue;
            if (key == "value" && child is JsonValue value && value.TryGetValue<string>(out var text))
            {
                if (!text.Contains("\"text\"", StringComparison.Ordinal) && !text.Contains("\"extra\"", StringComparison.Ordinal))
                    continue;
                var translated = await TranslatePlainAsync(text, translate, cancellationToken).ConfigureAwait(false);
                if (string.Equals(translated, text, StringComparison.Ordinal)) continue;
                clickEvent[key] = JsonValue.Create(translated);
                changed = true;
            }
            else if (await WalkAsync(child, translate, cancellationToken).ConfigureAwait(false))
            {
                changed = true;
            }
        }
        return changed;
    }
}
