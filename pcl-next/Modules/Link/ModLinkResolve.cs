using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MeloongCore;
using Newtonsoft.Json.Linq;

namespace PCL
{

    /// <summary>
    /// 官方渠道反查（阶段 2）：把清单里的文件按哈希反查到 Modrinth / CurseForge 的官方下载地址。
    /// <para>
    /// 目的只有一个 —— **少传**。能反查到官方文件时让加入者自己从 CDN 拉，
    /// 既不占房主的上行，也不压 EasyTier 节点；反查不到的才走房主直传。
    /// </para>
    /// <para>
    /// 两条口径必须对齐，错一个就全查不到：
    /// Modrinth <c>/v2/version_files</c> 认 <b>SHA1</b>；CurseForge <c>/v1/fingerprints</c> 认 <b>MurmurHash2 指纹</b>。
    /// 指纹只能由房主在扫描时算（加入者手上没有文件），所以清单里的 <c>CfFingerprint</c> 是这条链的前提。
    /// </para>
    /// </summary>
    public static class ModLinkResolve
    {

        private const string ModrinthEndpoint = "https://api.modrinth.com/v2/version_files";
        private const string CurseForgeEndpoint = "https://api.curseforge.com/v1/fingerprints/432";
        /// <summary>Modrinth 批量上限 1000，取 500 留余量，避免撞到单请求体积限制。</summary>
        private const int BatchSize = 500;

        private static readonly HttpClient Client = CreateClient();

        private static HttpClient CreateClient()
        {
            HttpClient client = new HttpClient();
            client.Timeout = TimeSpan.FromSeconds(20);
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "PCL-Next/" + ModBase.VersionBaseName);
            return client;
        }

        /// <summary>反查结果：清单里的相对路径 → 官方下载地址。</summary>
        public sealed class Resolved
        {
            public string Path { get; set; }
            public string Url { get; set; }
            /// <summary><c>Modrinth</c> 或 <c>CurseForge</c>。</summary>
            public string Source { get; set; }
            public override string ToString() => $"{Source}: {Path}";
        }

        /// <summary>
        /// 反查一批清单条目。先查 Modrinth（覆盖绝大多数 mod），未命中的再按指纹查 CurseForge。
        /// 单次查询失败不会中断整体：返回已经查到的部分，让调用方对剩下的走直传。
        /// </summary>
        public static async Task<List<Resolved>> ResolveAsync(IEnumerable<ModLinkSync.Entry> entries,
            IProgress<string> progress = null, CancellationToken ct = default)
        {
            List<ModLinkSync.Entry> input = (entries ?? Enumerable.Empty<ModLinkSync.Entry>())
                .Where(e => e is not null && !string.IsNullOrWhiteSpace(e.Path))
                .ToList();
            List<Resolved> result = new List<Resolved>();
            if (input.Count == 0)
                return result;

            Dictionary<string, string> modrinth = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            List<ModLinkSync.Entry> withSha1 = input.Where(e => !string.IsNullOrWhiteSpace(e.Sha1)).ToList();
            foreach (List<ModLinkSync.Entry> batch in Chunk(withSha1, BatchSize))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    Dictionary<string, string> found = await QueryModrinthAsync(batch.Select(e => e.Sha1).ToList(), ct)
                        .ConfigureAwait(false);
                    foreach (KeyValuePair<string, string> pair in found)
                        modrinth[pair.Key] = pair.Value;
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "[LinkResolve] Modrinth 反查失败，这批文件将改走房主直传");
                }
                progress?.Report($"Modrinth 已查 {Math.Min(batch.Count, withSha1.Count)} / {withSha1.Count}");
            }
            foreach (ModLinkSync.Entry entry in withSha1)
            {
                string url = modrinth.TryGetValue(entry.Sha1, out string hit) ? hit : null;
                if (!string.IsNullOrEmpty(url))
                    result.Add(new Resolved { Path = entry.Path, Url = url, Source = "Modrinth" });
            }

            // CurseForge 只在配了 API Key 时才有意义（没有 key 一律 403）
            if (string.IsNullOrWhiteSpace(ModSecret.CurseForgeAPIKey))
            {
                Logger.Info("[LinkResolve] 未配置 PCL_CURSEFORGE_API_KEY，跳过 CurseForge 反查");
                return result;
            }
            HashSet<string> claimed = result.Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            List<ModLinkSync.Entry> withFingerprint = input
                .Where(e => e.CfFingerprint.HasValue && !claimed.Contains(e.Path))
                .ToList();
            foreach (List<ModLinkSync.Entry> batch in Chunk(withFingerprint, BatchSize))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    Dictionary<uint, string> found = await QueryCurseForgeAsync(
                        batch.Select(e => e.CfFingerprint.Value).ToList(), ct).ConfigureAwait(false);
                    foreach (ModLinkSync.Entry entry in batch)
                    {
                        string url = found.TryGetValue(entry.CfFingerprint.Value, out string hit) ? hit : null;
                        if (!string.IsNullOrEmpty(url))
                            result.Add(new Resolved { Path = entry.Path, Url = url, Source = "CurseForge" });
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "[LinkResolve] CurseForge 反查失败，这批文件将改走房主直传");
                }
            }
            return result;
        }

        private static IEnumerable<List<T>> Chunk<T>(List<T> source, int size)
        {
            for (int i = 0; i < source.Count; i += size)
                yield return source.GetRange(i, Math.Min(size, source.Count - i));
        }

        /// <summary>
        /// Modrinth 按 SHA1 批量反查，返回 SHA1 → 下载地址。
        /// <para>
        /// 防冒充：逐条核对返回的 <c>files[0].hashes.sha1</c> 与查询用的 SHA1 一致。
        /// 光凭响应里的 key 匹配是不够的 —— 一个返回多文件的版本可能把别的文件排在前头。
        /// </para>
        /// </summary>
        public static async Task<Dictionary<string, string>> QueryModrinthAsync(List<string> sha1s,
            CancellationToken ct = default)
        {
            Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (sha1s is null || sha1s.Count == 0)
                return result;
            JObject body = new JObject
            {
                ["hashes"] = new JArray(sha1s.Where(s => !string.IsNullOrWhiteSpace(s))),
                ["algorithm"] = "sha1"
            };
            using StringContent content = new StringContent(body.ToString(Newtonsoft.Json.Formatting.None),
                Encoding.UTF8, "application/json");
            using HttpResponseMessage response = await Client.PostAsync(ModrinthEndpoint, content, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException("Modrinth 反查返回 " + (int)response.StatusCode);
            string text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseModrinthResponse(text);
        }

        /// <summary>
        /// 解析 Modrinth <c>/v2/version_files</c> 的响应，只保留「文件自身 SHA1 与查询键一致」的条目。
        /// <para>
        /// 单独的解析入口是为了能离线测：这段防冒充逻辑一旦失守，就会把某个版本的**另一个文件**当成目标文件，
        /// 下下来哈希对不上，表现为「全都下失败了」。
        /// </para>
        /// </summary>
        public static Dictionary<string, string> ParseModrinthResponse(string text)
        {
            Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(text))
                return result;
            JObject json = JObject.Parse(text);
            foreach (JProperty property in json.Properties())
            {
                JObject version = property.Value as JObject;
                if (version is null)
                    continue;
                JArray files = version["files"] as JArray;
                if (files is null)
                    continue;
                foreach (JObject file in files.OfType<JObject>())
                {
                    string url = (string)file["url"];
                    JObject hashes = file["hashes"] as JObject;
                    string sha1 = hashes is null ? null : (string)hashes["sha1"];
                    if (!string.IsNullOrEmpty(url) &&
                        string.Equals(sha1, property.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        result[property.Name] = url;
                        break;
                    }
                }
            }
            return result;
        }

        /// <summary>
        /// CurseForge 按指纹批量反查，返回指纹 → 下载地址。
        /// <c>downloadUrl</c> 为空的条目（作者禁止第三方分发）直接跳过，不猜 CDN 路径。
        /// </summary>
        public static async Task<Dictionary<uint, string>> QueryCurseForgeAsync(List<uint> fingerprints,
            CancellationToken ct = default)
        {
            Dictionary<uint, string> result = new Dictionary<uint, string>();
            if (fingerprints is null || fingerprints.Count == 0)
                return result;
            if (string.IsNullOrWhiteSpace(ModSecret.CurseForgeAPIKey))
                throw new InvalidOperationException("缺少 PCL_CURSEFORGE_API_KEY");
            JObject body = new JObject { ["fingerprints"] = new JArray(fingerprints) };
            using StringContent content = new StringContent(body.ToString(Newtonsoft.Json.Formatting.None),
                Encoding.UTF8, "application/json");
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Post, CurseForgeEndpoint) { Content = content };
            request.Headers.TryAddWithoutValidation("x-api-key", ModSecret.CurseForgeAPIKey);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");
            using HttpResponseMessage response = await Client.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException("CurseForge 反查返回 " + (int)response.StatusCode);
            string text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            return ParseCurseForgeResponse(text);
        }

        /// <summary>
        /// 解析 CurseForge <c>/v1/fingerprints</c> 的响应。
        /// <c>downloadUrl</c> 为空表示作者禁止第三方分发，跳过而不是猜 CDN 路径 —— 猜错就是下个 404。
        /// </summary>
        public static Dictionary<uint, string> ParseCurseForgeResponse(string text)
        {
            Dictionary<uint, string> result = new Dictionary<uint, string>();
            if (string.IsNullOrWhiteSpace(text))
                return result;
            JObject json = JObject.Parse(text);
            JArray matches = json["data"]?["exactMatches"] as JArray;
            if (matches is null)
                return result;
            foreach (JObject match in matches.OfType<JObject>())
            {
                JObject file = match["file"] as JObject;
                if (file is null)
                    continue;
                uint fingerprint = file["fileFingerprint"]?.Value<uint>() ?? 0;
                string url = (string)file["downloadUrl"];
                if (fingerprint == 0 || string.IsNullOrEmpty(url))
                    continue;
                result[fingerprint] = url;
            }
            return result;
        }

    }
}
