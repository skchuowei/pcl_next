using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using MeloongCore;
using PCL.Download.Servers;

namespace PCL
{
    /// <summary>
    /// 玩家名 → UUID 的解析：先问 Mojang 正版档案，查不到（或网络不可用）就回落到离线 UUID。
    /// 只做网络与计算，读写文件由调用方负责。
    /// </summary>
    internal static class ServerPlayerLookup
    {
        private static readonly Lazy<HttpClient> LazyClient = new(() =>
        {
            var handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All };
            var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                $"PCL-Next/{ModBase.VersionBaseName} (+https://github.com/skchuowei/pcl_next)");
            return client;
        });

        private static HttpClient Client => LazyClient.Value;

        /// <summary>
        /// 解析玩家 UUID。第二个返回值表示是否查到正版档案：
        /// false 时 UUID 是 <see cref="ServerPlayerList.OfflineUuid"/> 的结果，只适用于离线服务器。
        /// </summary>
        public static async Task<(string Uuid, bool Online)> ResolveAsync(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return ("", false);
            try
            {
                var url = "https://api.mojang.com/users/profiles/minecraft/" + Uri.EscapeDataString(name.Trim());
                using var response = await Client.GetAsync(url).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    using var document = JsonDocument.Parse(json);
                    if (document.RootElement.TryGetProperty("id", out var id) &&
                        ServerPlayerList.NormalizeUuid(id.GetString()) is { Length: > 0 } uuid)
                        return (uuid, true);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, $"查询玩家 {name} 的正版 UUID 失败，改用离线 UUID");
            }
            return (ServerPlayerList.OfflineUuid(name.Trim()), false);
        }
    }
}