using System.Text.Json;

namespace PCL.Core.Hotfix;

/// <summary>官方补丁索引选择结果。</summary>
public enum HotfixSelectionKind
{
    /// <summary>至少选中了一个适用于当前 Next 版本的补丁通道。</summary>
    Supported,
    /// <summary>当前 Next 版本已被官方宣布补丁更新支持终止（EOL）。</summary>
    Unsupported,
    /// <summary>当前 Next 版本仍受支持，但索引里没有覆盖它的补丁通道。</summary>
    NoApplicableChannel
}

/// <summary>官方补丁索引（schema=1）的解析与版本选择。
/// 该类型只依赖 BCL，不涉及网络与文件系统，便于单测与 GUI/CLI 复用。</summary>
public sealed class HotfixIndex
{
    public int Schema { get; init; } = 1;
    public string Name { get; init; } = "";
    public string UpdatedAt { get; init; } = "";
    /// <summary>低于此 VersionCode 的 Next 不再接收补丁插件更新；0 表示不设下限。</summary>
    public int MinSupportedNextVersionCode { get; init; }
    public string SupportEndedMessage { get; init; } = "";
    public List<HotfixPatchDefinition> Patches { get; init; } = new();

    /// <summary>默认的 EOL 提示文案。</summary>
    public const string DefaultSupportEndedMessage =
        "当前 pcl-next 版本的官方补丁更新支持已终止，不再接收新的补丁插件；启动器本身仍可正常更新。";

    /// <summary>解析并校验索引 JSON。失败返回 null 并给出原因。</summary>
    public static HotfixIndex? Parse(string? json, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(json))
        {
            error = "索引内容为空";
            return null;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip
            });
        }
        catch (Exception ex)
        {
            error = "索引不是合法的 JSON：" + ex.Message;
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "索引根节点必须是对象";
                return null;
            }

            if (!TryGetInt(root, "schema", out int schema, out string fieldError) || schema != 1)
            {
                error = string.IsNullOrEmpty(fieldError) ? "不支持的索引 schema，只接受 schema=1" : fieldError;
                return null;
            }

            if (!TryGetOptionalInt(root, "minSupportedNextVersionCode", 0, out int minSupported, out fieldError))
            {
                error = fieldError;
                return null;
            }
            if (minSupported < 0)
            {
                error = "minSupportedNextVersionCode 不能为负数";
                return null;
            }

            var index = new HotfixIndex
            {
                Schema = schema,
                Name = GetString(root, "name"),
                UpdatedAt = GetString(root, "updatedAt"),
                MinSupportedNextVersionCode = minSupported,
                SupportEndedMessage = GetString(root, "supportEndedMessage")
            };

            if (!root.TryGetProperty("patches", out var patchesElement) ||
                patchesElement.ValueKind != JsonValueKind.Array)
            {
                error = "索引缺少 patches 数组";
                return null;
            }

            var patchIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var extensionIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int patchIndex = 0;
            foreach (var patchElement in patchesElement.EnumerateArray())
            {
                string prefix = $"patches[{patchIndex}]";
                patchIndex++;
                if (patchElement.ValueKind != JsonValueKind.Object)
                {
                    error = prefix + " 必须是对象";
                    return null;
                }

                string id = GetString(patchElement, "id").Trim();
                if (!IsValidId(id))
                {
                    error = prefix + ".id 非法（需小写 ASCII 标识 a-z0-9 . _ -）";
                    return null;
                }
                string extensionId = GetString(patchElement, "extensionId").Trim();
                if (!IsValidId(extensionId))
                {
                    error = prefix + ".extensionId 非法（需小写 ASCII 标识 a-z0-9 . _ -）";
                    return null;
                }
                if (!patchIds.Add(id))
                {
                    error = prefix + ".id 重复：" + id;
                    return null;
                }
                if (!extensionIds.Add(extensionId))
                {
                    error = prefix + ".extensionId 重复：" + extensionId;
                    return null;
                }

                if (!patchElement.TryGetProperty("channels", out var channelsElement) ||
                    channelsElement.ValueKind != JsonValueKind.Array)
                {
                    error = prefix + ".channels 必须是数组";
                    return null;
                }

                var channels = new List<HotfixChannel>();
                int channelIndex = 0;
                foreach (var channelElement in channelsElement.EnumerateArray())
                {
                    string channelPrefix = $"{prefix}.channels[{channelIndex}]";
                    channelIndex++;
                    if (channelElement.ValueKind != JsonValueKind.Object)
                    {
                        error = channelPrefix + " 必须是对象";
                        return null;
                    }

                    string version = GetString(channelElement, "extensionVersion").Trim();
                    if (!IsValidVersion(version))
                    {
                        error = channelPrefix + ".extensionVersion 格式非法，例如 1.0.0";
                        return null;
                    }

                    if (!TryGetOptionalInt(channelElement, "nextMinVersionCode", 0, out int nextMin, out fieldError))
                    {
                        error = $"{channelPrefix}.{fieldError}";
                        return null;
                    }
                    if (!TryGetOptionalInt(channelElement, "nextMaxVersionCode", 0, out int nextMax, out fieldError))
                    {
                        error = $"{channelPrefix}.{fieldError}";
                        return null;
                    }
                    if (nextMin < 0 || nextMax < 0)
                    {
                        error = channelPrefix + " 的版本区间不能为负数";
                        return null;
                    }
                    if (nextMin > 0 && nextMax > 0 && nextMin > nextMax)
                    {
                        error = channelPrefix + " 的版本区间上下限颠倒";
                        return null;
                    }

                    string url = GetString(channelElement, "url").Trim();
                    if (!IsValidPackageUrl(url))
                    {
                        error = channelPrefix + ".url 必须是 http(s) 地址或索引相对路径";
                        return null;
                    }

                    string sha256 = GetString(channelElement, "sha256").Trim().ToLowerInvariant();
                    if (!IsSha256(sha256))
                    {
                        error = channelPrefix + ".sha256 必须是 64 位十六进制";
                        return null;
                    }

                    long size = 0;
                    if (channelElement.TryGetProperty("size", out var sizeElement) &&
                        sizeElement.ValueKind != JsonValueKind.Null)
                    {
                        if (sizeElement.ValueKind != JsonValueKind.Number || !sizeElement.TryGetInt64(out size) || size < 0)
                        {
                            error = channelPrefix + ".size 必须是非负整数";
                            return null;
                        }
                    }

                    channels.Add(new HotfixChannel
                    {
                        NextMinVersionCode = nextMin,
                        NextMaxVersionCode = nextMax,
                        ExtensionVersion = version,
                        Url = url,
                        Sha256 = sha256,
                        Size = size,
                        MinMinecraft = GetString(channelElement, "minMinecraft"),
                        MaxMinecraft = GetString(channelElement, "maxMinecraft"),
                        ReleasedAt = GetString(channelElement, "releasedAt"),
                        Notes = GetString(channelElement, "notes")
                    });
                }

                if (channels.Count == 0)
                {
                    error = prefix + ".channels 不能为空";
                    return null;
                }

                index.Patches.Add(new HotfixPatchDefinition
                {
                    Id = id,
                    ExtensionId = extensionId,
                    Name = string.IsNullOrWhiteSpace(GetString(patchElement, "name")) ? id : GetString(patchElement, "name").Trim(),
                    Severity = string.IsNullOrWhiteSpace(GetString(patchElement, "severity")) ? "normal" : GetString(patchElement, "severity").Trim(),
                    Description = GetString(patchElement, "description"),
                    Channels = channels
                });
            }

            return index;
        }
    }

    /// <summary>按当前 Next 的 VersionCode 选择补丁通道，并给出 EOL / 无适用通道的判定。</summary>
    public HotfixSelectionResult Select(int nextVersionCode)
    {
        if (MinSupportedNextVersionCode > 0 && nextVersionCode < MinSupportedNextVersionCode)
        {
            return new HotfixSelectionResult
            {
                Kind = HotfixSelectionKind.Unsupported,
                Message = string.IsNullOrWhiteSpace(SupportEndedMessage)
                    ? DefaultSupportEndedMessage
                    : SupportEndedMessage
            };
        }

        var selected = new List<HotfixSelection>();
        foreach (var patch in Patches)
        {
            HotfixChannel? best = null;
            foreach (var channel in patch.Channels)
            {
                if (!channel.Covers(nextVersionCode))
                    continue;
                if (best is null || CompareVersions(channel.ExtensionVersion, best.ExtensionVersion) > 0)
                    best = channel;
            }
            if (best is not null)
                selected.Add(new HotfixSelection { Patch = patch, Channel = best });
        }

        if (selected.Count == 0)
        {
            return new HotfixSelectionResult
            {
                Kind = HotfixSelectionKind.NoApplicableChannel,
                Message = "当前启动器版本没有适用的官方补丁通道"
            };
        }

        return new HotfixSelectionResult
        {
            Kind = HotfixSelectionKind.Supported,
            Selected = selected
        };
    }

    /// <summary>比较两个版本号（数字段 + 可选预发布后缀）。返回值 &gt;0 表示 a 更新。</summary>
    public static int CompareVersions(string? a, string? b)
    {
        string left = (a ?? "").Trim();
        string right = (b ?? "").Trim();
        if (left.Length == 0 && right.Length == 0) return 0;
        if (left.Length == 0) return -1;
        if (right.Length == 0) return 1;

        // 去掉 build metadata
        int plusA = left.IndexOf('+');
        if (plusA >= 0) left = left[..plusA];
        int plusB = right.IndexOf('+');
        if (plusB >= 0) right = right[..plusB];

        string coreA = left, preA = "";
        string coreB = right, preB = "";
        int dashA = left.IndexOf('-');
        if (dashA >= 0) { coreA = left[..dashA]; preA = left[(dashA + 1)..]; }
        int dashB = right.IndexOf('-');
        if (dashB >= 0) { coreB = right[..dashB]; preB = right[(dashB + 1)..]; }

        string[] partsA = coreA.Split('.');
        string[] partsB = coreB.Split('.');
        int count = Math.Max(partsA.Length, partsB.Length);
        for (int i = 0; i < count; i++)
        {
            long na = i < partsA.Length && long.TryParse(partsA[i], out long va) ? va : 0;
            long nb = i < partsB.Length && long.TryParse(partsB[i], out long vb) ? vb : 0;
            if (na != nb) return na > nb ? 1 : -1;
        }

        // 数字段相同时：无预发布后缀 > 有预发布后缀
        bool hasPreA = preA.Length > 0;
        bool hasPreB = preB.Length > 0;
        if (!hasPreA && !hasPreB) return 0;
        if (!hasPreA) return 1;
        if (!hasPreB) return -1;
        return string.Compare(preA, preB, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsValidId(string? id) =>
        !string.IsNullOrEmpty(id) &&
        System.Text.RegularExpressions.Regex.IsMatch(id, @"^[a-z0-9][a-z0-9._-]{1,63}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static bool IsValidVersion(string? version) =>
        !string.IsNullOrEmpty(version) &&
        System.Text.RegularExpressions.Regex.IsMatch(version, @"^[0-9]+(\.[0-9]+){0,3}([-+][0-9A-Za-z.-]+)?$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    public static bool IsSha256(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length == 64 &&
        value.All(c => Uri.IsHexDigit(c));

    private static bool IsValidPackageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                   (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }
        if (url.Contains("..", StringComparison.Ordinal)) return false;
        if (Path.IsPathRooted(url) || url.Contains(':')) return false;
        return true;
    }

    private static string GetString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value)) return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            _ => ""
        };
    }

    private static bool TryGetInt(JsonElement element, string name, out int value, out string error)
    {
        value = 0;
        error = "";
        if (!element.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
        {
            error = $"缺少必填整数字段 {name}";
            return false;
        }
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out value))
        {
            error = $"{name} 必须是整数";
            return false;
        }
        return true;
    }

    private static bool TryGetOptionalInt(JsonElement element, string name, int fallback, out int value, out string error)
    {
        value = fallback;
        error = "";
        if (!element.TryGetProperty(name, out var prop) || prop.ValueKind == JsonValueKind.Null)
            return true;
        if (prop.ValueKind != JsonValueKind.Number || !prop.TryGetInt32(out value))
        {
            error = $"{name} 必须是整数";
            return false;
        }
        return true;
    }
}

/// <summary>索引中的一个补丁条目（可包含多个 Next 版本通道）。</summary>
public sealed class HotfixPatchDefinition
{
    public string Id { get; init; } = "";
    public string ExtensionId { get; init; } = "";
    public string Name { get; init; } = "";
    public string Severity { get; init; } = "normal";
    public string Description { get; init; } = "";
    public List<HotfixChannel> Channels { get; init; } = new();
}

/// <summary>某个补丁对一段 Next VersionCode 区间的扩展包声明。</summary>
public sealed class HotfixChannel
{
    /// <summary>覆盖的 Next VersionCode 下限（含）；0 表示无下限。</summary>
    public int NextMinVersionCode { get; init; }
    /// <summary>覆盖的 Next VersionCode 上限（含）；0 表示无上限。</summary>
    public int NextMaxVersionCode { get; init; }
    public string ExtensionVersion { get; init; } = "";
    public string Url { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public long Size { get; init; }
    public string MinMinecraft { get; init; } = "";
    public string MaxMinecraft { get; init; } = "";
    public string ReleasedAt { get; init; } = "";
    public string Notes { get; init; } = "";

    public bool Covers(int nextVersionCode) =>
        (NextMinVersionCode == 0 || nextVersionCode >= NextMinVersionCode) &&
        (NextMaxVersionCode == 0 || nextVersionCode <= NextMaxVersionCode);
}

public sealed class HotfixSelection
{
    public HotfixPatchDefinition Patch { get; init; } = new();
    public HotfixChannel Channel { get; init; } = new();
}

public sealed class HotfixSelectionResult
{
    public HotfixSelectionKind Kind { get; init; }
    public string Message { get; init; } = "";
    public List<HotfixSelection> Selected { get; init; } = new();
}