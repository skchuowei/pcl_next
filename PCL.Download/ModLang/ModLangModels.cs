namespace PCL.Download;

/// <summary>
/// Mod 语言文件的格式。MC 1.13 起为 JSON（lang/en_us.json），更早为 key=value 的 .lang。
/// </summary>
public enum ModLangKind
{
    /// <summary>现代 JSON 语言文件。</summary>
    Json,

    /// <summary>1.12 及更早的 key=value 语言文件。</summary>
    LegacyLang,
}

/// <summary>
/// 一个 jar 内可汉化的源语言文件（目前只认 en_us）。
/// </summary>
public sealed class ModLangSource
{
    /// <summary>源文件在 jar 内的完整路径，例如 assets/foo/lang/en_us.json。</summary>
    public string EntryPath { get; init; } = "";

    /// <summary>准备写入的目标路径，例如 assets/foo/lang/zh_cn.json。</summary>
    public string TargetEntryPath { get; init; } = "";

    /// <summary>源文件格式。</summary>
    public ModLangKind Kind { get; init; }

    /// <summary>目标文件是否已存在（大小写不敏感）。</summary>
    public bool TargetExists { get; init; }

    /// <summary>源文件键值对数量；读取失败时为 -1。</summary>
    public int KeyCount { get; init; }

    /// <summary>读取失败时的原因。</summary>
    public string? Error { get; init; }
}

/// <summary>
/// 一个 Mod jar 的语言文件扫描结果。
/// </summary>
public sealed class ModLangMod
{
    /// <summary>jar 的完整路径。</summary>
    public string FullPath { get; init; } = "";

    /// <summary>文件名，例如 foo-1.0.jar。</summary>
    public string FileName { get; init; } = "";

    /// <summary>文件大小（字节）。</summary>
    public long Size { get; init; }

    /// <summary>可汉化的英文源文件列表。</summary>
    public List<ModLangSource> Sources { get; init; } = new();

    /// <summary>jar 内是否已有简体中文语言文件。</summary>
    public bool HasZhCn { get; init; }

    /// <summary>jar 内是否有文言（lzh）语言文件。</summary>
    public bool HasLzh => LzhEntryPaths.Count > 0;

    /// <summary>文言语言文件在 jar 内的路径列表。</summary>
    public List<string> LzhEntryPaths { get; init; } = new();

    /// <summary>文言语言文件的键值对总数（读取失败的文件按 0 计）。</summary>
    public int LzhKeyCount { get; init; }

    /// <summary>是否存在可翻译的源文件（en_us）。</summary>
    public bool HasSource => Sources.Count > 0;
}

/// <summary>
/// 一次写回任务的补丁：把某个目标语言文件写成给定的键值对。
/// </summary>
public sealed class ModLangPatch
{
    /// <summary>来源文件路径（用于日志与文言彩蛋）。</summary>
    public string SourceEntryPath { get; init; } = "";

    /// <summary>要写入的目标文件路径。</summary>
    public string TargetEntryPath { get; init; } = "";

    /// <summary>目标文件格式。</summary>
    public ModLangKind Kind { get; init; } = ModLangKind.Json;

    /// <summary>完整的键值对（通常包含源文件所有键，未翻译的保留英文）。</summary>
    public Dictionary<string, string> Entries { get; init; } = new();
}

/// <summary>
/// 写回结果。
/// </summary>
public sealed class ModLangApplyResult
{
    /// <summary>是否成功。</summary>
    public bool Ok { get; init; }

    /// <summary>失败原因；成功时为 null。</summary>
    public string? Error { get; init; }

    /// <summary>本次写回前生成的备份文件路径；未备份时为 null。</summary>
    public string? BackupPath { get; init; }

    /// <summary>实际写入的目标文件数量。</summary>
    public int WrittenFiles { get; init; }

    /// <summary>失败后是否已用备份回滚原 jar。</summary>
    public bool RolledBack { get; init; }
}

/// <summary>
/// 语言文件读取/写入/校验工具。纯 BCL，不依赖 WPF。
/// </summary>
public static class ModLangDocument
{
    private static readonly System.Text.RegularExpressions.Regex CjkRegex = new(
        @"[\u3400-\u4DBF\u4E00-\u9FFF\uF900-\uFAFF]",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex PlaceholderRegex = new(
        @"%(?:\d+\$)?[sdf]|%%",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex KeyLikeRegex = new(
        @"^[a-z0-9_.:-]+$",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex PlaceholderOnlyRegex = new(
        @"^(?:%(?:\d+\$)?[sdf]|%%|\s|[/\\|:.,;+\-])*$",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// 读取 JSON 语言文件为有序键值对。非字符串值按原始 JSON 文本保留，避免丢键。
    /// </summary>
    public static Dictionary<string, string> ReadJson(Stream stream)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new StreamReader(stream, new System.Text.UTF8Encoding(false), true);
        var text = reader.ReadToEnd();
        if (string.IsNullOrWhiteSpace(text)) return result;

        var node = System.Text.Json.Nodes.JsonNode.Parse(
            text,
            nodeOptions: null,
            documentOptions: new System.Text.Json.JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
            });
        if (node is not System.Text.Json.Nodes.JsonObject obj) return result;

        foreach (var pair in obj)
        {
            if (pair.Value is System.Text.Json.Nodes.JsonValue value &&
                value.TryGetValue<string>(out var str))
            {
                result[pair.Key] = str;
            }
            else
            {
                result[pair.Key] = pair.Value?.ToJsonString() ?? "";
            }
        }

        return result;
    }

    /// <summary>
    /// 读取 legacy .lang（key=value）。注释与空行忽略。
    /// </summary>
    public static Dictionary<string, string> ReadLegacy(Stream stream)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = new StreamReader(stream, new System.Text.UTF8Encoding(false), true);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var index = line.IndexOf('=');
            if (index <= 0) continue;
            var key = line[..index].Trim();
            if (key.Length == 0) continue;
            result[key] = line[(index + 1)..];
        }

        return result;
    }

    /// <summary>
    /// 写出 JSON 语言文件：两空格缩进、中文不转义、UTF-8 无 BOM、末尾换行。
    /// </summary>
    public static string WriteJson(IReadOnlyDictionary<string, string> entries)
    {
        var obj = new System.Text.Json.Nodes.JsonObject();
        foreach (var pair in entries) obj[pair.Key] = pair.Value;
        return obj.ToJsonString(new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        }) + "\n";
    }

    /// <summary>
    /// 写出 legacy .lang。
    /// </summary>
    public static string WriteLegacy(IReadOnlyDictionary<string, string> entries)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var pair in entries)
        {
            builder.Append(pair.Key).Append('=').Append(pair.Value).Append('\n');
        }

        return builder.ToString();
    }

    /// <summary>
    /// 判断一个值是否值得送去机器翻译：跳过空串、已有中文、纯符号/数字、带颜色码、以及疑似翻译键的值。
    /// </summary>
    public static bool ShouldTranslate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        if (value.Contains('§')) return false;
        if (CjkRegex.IsMatch(value)) return false;
        if (!value.Any(static c => c is >= 'A' and <= 'Z' or >= 'a' and <= 'z')) return false;
        if (PlaceholderOnlyRegex.IsMatch(value)) return false;

        var trimmed = value.Trim();
        if (trimmed.Contains('.') && !trimmed.Contains(' ') && KeyLikeRegex.IsMatch(trimmed)) return false;

        return true;
    }

    /// <summary>
    /// 提取 %s / %1$s / %d / %% 类占位符（保持出现顺序）。
    /// </summary>
    public static List<string> GetPlaceholders(string value)
    {
        var list = new List<string>();
        foreach (System.Text.RegularExpressions.Match match in PlaceholderRegex.Matches(value))
        {
            list.Add(match.Value);
        }

        return list;
    }

    /// <summary>
    /// 校验译文与原文的占位符多重集是否一致。不一致时调用方应保留原文，避免写坏格式串。
    /// </summary>
    public static bool PlaceholdersMatch(string source, string translated)
    {
        var left = GetPlaceholders(source);
        var right = GetPlaceholders(translated);
        if (left.Count != right.Count) return false;
        left.Sort(StringComparer.Ordinal);
        right.Sort(StringComparer.Ordinal);
        for (var i = 0; i < left.Count; i++)
        {
            if (!string.Equals(left[i], right[i], StringComparison.Ordinal)) return false;
        }

        return true;
    }

    /// <summary>
    /// 从 jar 条目读取语言文件。
    /// </summary>
    public static Dictionary<string, string> ReadEntry(System.IO.Compression.ZipArchiveEntry entry, ModLangKind kind)
    {
        using var stream = entry.Open();
        return kind == ModLangKind.Json ? ReadJson(stream) : ReadLegacy(stream);
    }

    /// <summary>
    /// 把源语言文件名替换为目标语言文件名（保持目录与扩展名）。
    /// </summary>
    public static string BuildTargetPath(string sourceEntryPath, ModLangKind kind)
    {
        var normalized = NormalizeEntryPath(sourceEntryPath);
        var slash = normalized.LastIndexOf('/');
        var directory = slash >= 0 ? normalized[..(slash + 1)] : "";
        return directory + (kind == ModLangKind.Json ? "zh_cn.json" : "zh_CN.lang");
    }

    /// <summary>
    /// 统一 zip 内路径分隔符，去掉开头的斜杠。
    /// </summary>
    public static string NormalizeEntryPath(string path) =>
        path.Replace('\\', '/').TrimStart('/');
}
