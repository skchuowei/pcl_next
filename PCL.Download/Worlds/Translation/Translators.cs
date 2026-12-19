using System.Text;
using System.Text.Json;

namespace PCL.Download.Worlds.Translation;

/// <summary>把一段中文文本译成目标语言；返回 null 表示「无法翻译，保持原文」。</summary>
public interface ITextTranslator
{
    /// <summary>目标语言标识，如 <c>zh-Hant</c> / <c>en</c>。</summary>
    string Id { get; }

    Task<string?> TranslateAsync(string text, CancellationToken cancellationToken = default);
}

/// <summary>简体 ↔ 繁体，完全离线（单字表 + 高频繁用词表）。</summary>
public sealed class OfflineChineseTranslator : ITextTranslator
{
    private readonly bool _toTraditional;
    private readonly Dictionary<string, string> _phrases = new(StringComparer.Ordinal);
    private readonly string[] _phraseKeys;

    public OfflineChineseTranslator(string targetLanguage)
    {
        var normalized = targetLanguage.Replace('_', '-').ToLowerInvariant();
        _toTraditional = normalized is "zh-hant" or "zh-tw" or "zh-hk" or "zh-mo";
        Id = _toTraditional ? "zh-Hant" : "zh-Hans";

        foreach (var (traditional, simplified) in ChineseConversionTable.Phrases)
        {
            var key = _toTraditional ? simplified : traditional;
            var value = _toTraditional ? traditional : simplified;
            _phrases[key] = value;
        }
        _phraseKeys = [.. _phrases.Keys.OrderByDescending(key => key.Length)];
    }

    public string Id { get; }

    public Task<string?> TranslateAsync(string text, CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(Convert(text));

    public string Convert(string text)
    {
        var builder = new StringBuilder(text.Length);
        var index = 0;
        while (index < text.Length)
        {
            string? matched = null;
            foreach (var key in _phraseKeys)
            {
                if (index + key.Length > text.Length) continue;
                if (string.CompareOrdinal(text, index, key, 0, key.Length) != 0) continue;
                matched = key;
                break;
            }

            if (matched is not null)
            {
                builder.Append(_phrases[matched]);
                index += matched.Length;
                continue;
            }

            var ch = text[index++];
            builder.Append(_toTraditional
                ? ChineseConversionTable.TryGetSimplifiedToTraditional(ch, out var traditional) ? traditional : ch
                : ChineseConversionTable.TryGetTraditionalToSimplified(ch, out var simplified) ? simplified : ch);
        }
        return builder.ToString();
    }
}

/// <summary>Google 免费翻译端点（gtx）。匿名可用，但可能被限流；失败一律返回 null。</summary>
public sealed class GoogleWebTranslator : ITextTranslator
{
    private static readonly HttpClient SharedClient = new() { Timeout = TimeSpan.FromSeconds(12) };
    private readonly HttpClient _client;
    private readonly string _source;

    public GoogleWebTranslator(string targetLanguage, string sourceLanguage = "zh-CN", HttpClient? client = null)
    {
        Id = Normalize(targetLanguage);
        _source = Normalize(sourceLanguage);
        _client = client ?? SharedClient;
    }

    public string Id { get; }

    public async Task<string?> TranslateAsync(string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var url = "https://translate.googleapis.com/translate_a/single?client=gtx&dt=t"
                  + $"&sl={Uri.EscapeDataString(_source)}&tl={Uri.EscapeDataString(Id)}"
                  + $"&q={Uri.EscapeDataString(text)}";
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", "PCL-Next/world-text-translator");
                using var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode) continue;
                var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                var translated = Parse(body);
                if (!string.IsNullOrWhiteSpace(translated)) return translated;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // 超时：重试
            }
            catch (HttpRequestException)
            {
                // 网络错误：重试
            }

            if (attempt < 2)
                await Task.Delay(300 * (attempt + 1), cancellationToken).ConfigureAwait(false);
        }
        return null;
    }

    private static string? Parse(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() == 0) return null;
            var builder = new StringBuilder();
            foreach (var segment in root[0].EnumerateArray())
            {
                if (segment.ValueKind != JsonValueKind.Array || segment.GetArrayLength() == 0) continue;
                if (segment[0].ValueKind == JsonValueKind.String) builder.Append(segment[0].GetString());
            }
            return builder.Length == 0 ? null : builder.ToString();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Normalize(string language)
    {
        var value = language.Replace('_', '-').Trim();
        return value.ToLowerInvariant() switch
        {
            "zh" or "zh-cn" or "zh-hans" => "zh-CN",
            "zh-tw" or "zh-hk" or "zh-mo" => "zh-TW",
            "zh-hant" => "zh-TW",
            _ => value
        };
    }
}

/// <summary>给任意翻译器套一层内存缓存，避免同一句话反复请求。</summary>
public sealed class CachingTranslator(ITextTranslator inner) : ITextTranslator
{
    private readonly Dictionary<string, string?> _cache = new(StringComparer.Ordinal);

    public string Id => inner.Id;

    public async Task<string?> TranslateAsync(string text, CancellationToken cancellationToken = default)
    {
        if (_cache.TryGetValue(text, out var cached)) return cached;
        var result = await inner.TranslateAsync(text, cancellationToken).ConfigureAwait(false);
        _cache[text] = result;
        return result;
    }
}

public static class TranslatorFactory
{
    /// <summary>繁简互转走离线字表，其它语言走在线机翻。</summary>
    public static ITextTranslator Create(string targetLanguage, string sourceLanguage = "zh-CN", HttpClient? client = null)
    {
        var normalized = targetLanguage.Replace('_', '-').ToLowerInvariant();
        ITextTranslator translator = normalized is "zh-hant" or "zh-hans" or "zh-tw" or "zh-hk" or "zh-cn" or "zh-mo"
            ? new OfflineChineseTranslator(targetLanguage)
            : new GoogleWebTranslator(targetLanguage, sourceLanguage, client);
        return new CachingTranslator(translator);
    }
}
