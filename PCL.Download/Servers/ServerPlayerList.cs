using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PCL.Download.Servers;

/// <summary>whitelist.json / ops.json 中的一条玩家记录。</summary>
public sealed class ServerPlayerEntry
{
    public string Name { get; set; } = "";
    public string Uuid { get; set; } = "";
    /// <summary>仅 ops 有意义：1-4，4 为最高权限。</summary>
    public int Level { get; set; } = 4;
    public bool BypassesPlayerLimit { get; set; }
}

/// <summary>
/// 服务端白名单与 OP 列表的文件级读写。
/// <para>
/// 只做文件层：不依赖运行中的服务器，格式与 Vanilla 保持一致
/// （whitelist 为 <c>[{"uuid","name"}]</c>，ops 另带 <c>level</c> / <c>bypassesPlayerLimit</c>）。
/// 服务器正在运行时改文件需要 <c>whitelist reload</c> 或重启才生效，由调用方负责提示。
/// </para>
/// </summary>
public static class ServerPlayerList
{
    public const string WhitelistFileName = "whitelist.json";
    public const string OpsFileName = "ops.json";

    /// <summary>解析 whitelist.json；空内容、格式错误或非数组都返回空列表。</summary>
    public static IReadOnlyList<ServerPlayerEntry> ParseWhitelist(string? json)
        => Parse(json, isOps: false);

    /// <summary>解析 ops.json；空内容、格式错误或非数组都返回空列表。</summary>
    public static IReadOnlyList<ServerPlayerEntry> ParseOps(string? json)
        => Parse(json, isOps: true);

    /// <summary>序列化 whitelist.json（两空格缩进，与 Vanilla 写出的格式一致）。</summary>
    public static string WriteWhitelist(IEnumerable<ServerPlayerEntry> players)
        => BuildJson(players, isOps: false);

    /// <summary>序列化 ops.json。</summary>
    public static string WriteOps(IEnumerable<ServerPlayerEntry> players)
        => BuildJson(players, isOps: true);

    /// <summary>按名字或 UUID 查找已有条目（大小写不敏感，UUID 忽略横线）。</summary>
    public static ServerPlayerEntry? Find(IEnumerable<ServerPlayerEntry> players, string nameOrUuid)
    {
        var key = (nameOrUuid ?? "").Trim();
        if (key.Length == 0) return null;
        var compact = key.Replace("-", "");
        return players.FirstOrDefault(p =>
            string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(p.Uuid.Replace("-", ""), compact, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>归一化为 8-4-4-4-12 的小写 UUID；无法识别时返回空串。</summary>
    public static string NormalizeUuid(string? uuid)
    {
        var raw = (uuid ?? "").Replace("-", "").Trim();
        if (raw.Length != 32 || !raw.All(Uri.IsHexDigit)) return "";
        raw = raw.ToLowerInvariant();
        return $"{raw[..8]}-{raw[8..12]}-{raw[12..16]}-{raw[16..20]}-{raw[20..]}";
    }

    /// <summary>
    /// 离线模式玩家的 UUID：与 Java <c>UUID.nameUUIDFromBytes("OfflinePlayer:" + name)</c> 等价
    /// （MD5 + 版本 3 与 RFC 4122 变体位）。服务器在线模式会用正版 UUID，二者不能混用。
    /// </summary>
    public static string OfflineUuid(string name)
    {
        var digest = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + (name ?? "")));
        digest[6] = (byte)((digest[6] & 0x0F) | 0x30); // version 3
        digest[8] = (byte)((digest[8] & 0x3F) | 0x80); // IETF variant
        return NormalizeUuid(Convert.ToHexString(digest));
    }

    private static IReadOnlyList<ServerPlayerEntry> Parse(string? json, bool isOps)
    {
        var result = new List<ServerPlayerEntry>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            if (JsonNode.Parse(json) is not JsonArray array) return result;
            foreach (var node in array)
            {
                if (node is not JsonObject item) continue;
                var name = GetString(item, "name");
                var uuid = NormalizeUuid(GetString(item, "uuid"));
                if (name.Length == 0 && uuid.Length == 0) continue;
                result.Add(new ServerPlayerEntry
                {
                    Name = name,
                    Uuid = uuid,
                    Level = isOps ? GetInt(item, "level", 4) : 4,
                    BypassesPlayerLimit = isOps && GetBool(item, "bypassesPlayerLimit")
                });
            }
        }
        catch (Exception)
        {
            // 文件被手工改坏时按空列表处理，避免整个设置页打不开
        }
        return result;
    }

    private static string BuildJson(IEnumerable<ServerPlayerEntry> players, bool isOps)
    {
        var array = new JsonArray();
        foreach (var player in players)
        {
            var item = new JsonObject
            {
                ["uuid"] = NormalizeUuid(player.Uuid),
                ["name"] = player.Name ?? ""
            };
            if (isOps)
            {
                item["level"] = Math.Clamp(player.Level, 1, 4);
                item["bypassesPlayerLimit"] = player.BypassesPlayerLimit;
            }
            array.Add(item);
        }
        return array.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static string GetString(JsonObject item, string key)
    {
        foreach (var pair in item)
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                return pair.Value?.GetValue<string>() ?? "";
        return "";
    }

    private static int GetInt(JsonObject item, string key, int fallback)
    {
        foreach (var pair in item)
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                return pair.Value is null ? fallback : Convert.ToInt32(pair.Value.ToString());
        return fallback;
    }

    private static bool GetBool(JsonObject item, string key)
    {
        foreach (var pair in item)
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
                return string.Equals(pair.Value?.ToString(), "true", StringComparison.OrdinalIgnoreCase);
        return false;
    }
}