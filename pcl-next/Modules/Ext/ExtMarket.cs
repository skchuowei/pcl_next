using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MeloongCore;
using Newtonsoft.Json.Linq;

namespace PCL
{
    /// <summary>市场中的一个扩展条目。字段来自索引；<see cref="Error"/> 非空表示校验失败（不展示为可安装）。</summary>
    internal class ExtMarketEntry
    {
        public string Id = "";
        public string Name = "";
        public string Description = "";
        public string Author = "";
        public string AuthorLogin = "";
        public string Repository = "";
        public string ManifestUrl = "";
        public string Level = "L0";
        public string Version = "";
        public string PackageUrl = "";
        public string Sha256 = "";
        public string UpdatedAt = "";
        public string Group = "";
        public List<string> Tags = new List<string>();
        public long Downloads;
        /// <summary>"index" 表示来自静态索引；"topic" 表示来自 GitHub Topic 兜底搜索。</summary>
        public string Source = "index";
        /// <summary>校验失败原因；空串为通过。</summary>
        public string Error = "";
        /// <summary>兜底路径拿不到包地址/校验值时为 false，UI 应只展示不允许安装。</summary>
        public bool Installable = true;
        public string Note = "";

        public bool IsValid => Error.Length == 0;
        public bool IsCodeLevel => string.Equals(Level, "L1", StringComparison.OrdinalIgnoreCase);
        public string DisplayAuthor => string.IsNullOrEmpty(Author) ? AuthorLogin : Author;
    }

    /// <summary>一次市场加载的结果。</summary>
    internal class ExtMarketResult
    {
        public List<ExtMarketEntry> Entries = new List<ExtMarketEntry>();
        public List<string> Errors = new List<string>();
        public bool FromCache;
        public bool Stale;
        public bool RateLimited;
        public DateTimeOffset? RateLimitReset;
        public DateTimeOffset? GeneratedAt;
        public string SourceLabel = "";

        /// <summary>通过校验、可展示的条目。</summary>
        public IEnumerable<ExtMarketEntry> Valid => Entries.Where(entry => entry.IsValid);
        /// <summary>校验失败的条目（UI 可折叠展示，便于作者自查）。</summary>
        public IEnumerable<ExtMarketEntry> Invalid => Entries.Where(entry => !entry.IsValid);
    }

    /// <summary>
    /// 扩展市场客户端（E4 阶段 2）：读静态索引 → 校验条目 → 索引不可用时按 Topic 兜底发现。
    ///
    /// 与参考实现的差异（见 docs/plans/计划-扩展市场.md §3.2）：
    ///   - 只接受一种索引形态，不做多 schema 启发式兼容；
    ///   - 统计字段（updatedAt / downloads）由索引提供，客户端不再逐仓库打 API；
    ///   - 兜底路径拿不到 sha256 时条目标记为不可安装（宁可只读，也不装无校验值的包）。
    ///
    /// 所有方法同步阻塞，调用方必须放后台线程。
    /// </summary>
    internal static class ExtMarket
    {
        /// <summary>内置 GitHub Topic。与 nex 的 pclnexplugin 分开，避免两个启动器互相串包。</summary>
        public const string Topic = "pclnext-plugin";
        /// <summary>仓库根清单文件名（与包内清单同名，作者只需维护一份）。</summary>
        public const string ManifestFileName = "plugin.json";

        /// <summary>
        /// 官方静态索引地址（索引仓 pcl-next-market，由 Actions 每小时生成）。
        /// 置空则跳过索引、直接走 Topic 兜底。
        /// </summary>
        public static string IndexUrl =
            "https://raw.githubusercontent.com/skchuowei/pcl-next-market/refs/heads/main/market/index.json";

        /// <summary>索引 TTL；超过后重新拉取，拉取失败回退旧缓存并标 Stale。</summary>
        public static readonly TimeSpan IndexTtl = TimeSpan.FromMinutes(30);
        /// <summary>兜底搜索时每页条数（GitHub 上限 100）。</summary>
        public const int TopicPerPage = 100;
        /// <summary>兜底搜索最多翻几页。</summary>
        public const int TopicMaxPages = 3;
        /// <summary>兜底路径并发抓 manifest 的线程数。</summary>
        public const int ManifestParallelism = 4;

        private static readonly Regex Sha256Regex = new Regex("^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant);
        private static readonly Regex GitHubRepoRegex =
            new Regex(@"^(?:https?://)?(?:www\.)?github\.com/(?<owner>[A-Za-z0-9._-]+)/(?<name>[A-Za-z0-9._-]+)/?$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex RawManifestRegex =
            new Regex(@"^(?:https?://)?raw\.githubusercontent\.com/(?<owner>[A-Za-z0-9._-]+)/(?<name>[A-Za-z0-9._-]+)/",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex ReleaseAssetRegex =
            new Regex(@"^(?:https?://)?(?:www\.)?github\.com/(?<owner>[A-Za-z0-9._-]+)/(?<name>[A-Za-z0-9._-]+)/releases/download/(?<tag>[^/]+)/",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // ── 加载 ──────────────────────────────────────────────

        /// <summary>正常入口：优先读索引，索引不可用（未配置 / 404 / 解析失败 / 限流）时按 Topic 兜底。</summary>
        public static ExtMarketResult Load()
        {
            var result = new ExtMarketResult();

            if (!string.IsNullOrEmpty(IndexUrl))
            {
                try
                {
                    string json = ModGitHub.GetTextCached(IndexUrl, ModGitHub.AcceptRaw, IndexTtl,
                        out bool stale);
                    // stale=true 表示本次内容来自过期缓存（实时拉取失败），用于界面提示「可能过期」
                    result.FromCache = stale;
                    result.Stale = stale;
                    if (json is null)
                    {
                        result.Errors.Add("索引文件不存在（404）：" + ModGitHub.CachePath(IndexUrl));
                    }
                    else
                    {
                        LoadFromText(json, "index", result);
                        result.SourceLabel = "静态索引";
                        if (result.Entries.Count > 0 || result.Errors.Count == 0) return result;
                    }
                }
                catch (GitHubRateLimitException ex)
                {
                    result.RateLimited = true;
                    result.RateLimitReset = ex.ResetAt;
                    result.Errors.Add(ex.Message);
                }
                catch (Exception ex)
                {
                    result.Errors.Add("索引加载失败：" + ex.Message);
                }
            }
            else
            {
                result.Errors.Add("尚未配置官方索引地址（ExtMarket.IndexUrl 为空），本次使用 Topic 兜底");
            }

            DiscoverTopic(result);
            return result;
        }

        /// <summary>
        /// 解析索引文本并追加条目。<paramref name="source"/> 为 "index" 或 "topic"。
        /// 只接受 <c>{version:1, plugins:[...]}</c>；出现 <c>topics</c> 一律拒绝（GitHub Topic 由客户端内置维护）。
        /// </summary>
        public static void LoadFromText(string json, string source, ExtMarketResult result)
        {
            JObject root;
            try
            {
                root = JObject.Parse(json);
            }
            catch (Exception ex)
            {
                result.Errors.Add("索引不是合法 JSON：" + ex.Message);
                return;
            }

            if (root["topics"] is not null)
            {
                result.Errors.Add("索引不允许声明 topics：GitHub Topic 由客户端内置维护");
                return;
            }

            int version = root["schema"]?.ToObject<int>() ?? root["version"]?.ToObject<int>() ?? 0;
            if (version != 1)
            {
                result.Errors.Add($"不支持的索引版本 version={version}，只接受 1");
                return;
            }

            string generatedAt = root["generatedAt"]?.ToString() ?? "";
            if (!string.IsNullOrEmpty(generatedAt))
            {
                try { result.GeneratedAt = DateTimeOffset.Parse(generatedAt); }
                catch { }
            }

            string group = root["group"]?.ToString() ?? "";
            var inheritedTags = ReadStringArray(root["tags"]);

            var plugins = root["plugins"];
            if (plugins is not JArray array)
            {
                result.Errors.Add("索引缺少 plugins 数组");
                return;
            }

            foreach (var token in array)
            {
                if (token is not JObject item)
                {
                    result.Errors.Add("plugins 中存在非对象条目，已跳过");
                    continue;
                }

                var entry = new ExtMarketEntry
                {
                    Id = item["id"]?.ToString() ?? "",
                    Name = item["name"]?.ToString() ?? "",
                    Description = item["description"]?.ToString() ?? "",
                    Repository = item["repository"]?.ToString() ?? "",
                    ManifestUrl = item["manifestUrl"]?.ToString() ?? "",
                    Level = item["level"]?.ToString() ?? "L0",
                    Version = item["version"]?.ToString() ?? "",
                    PackageUrl = item["packageUrl"]?.ToString() ?? "",
                    Sha256 = item["sha256"]?.ToString() ?? "",
                    UpdatedAt = item["updatedAt"]?.ToString() ?? "",
                    Group = FirstNonEmpty(item["group"]?.ToString(), group),
                    Source = source
                };
                entry.Downloads = item["downloads"]?.ToObject<long>() ?? 0;
                entry.Tags = ReadStringArray(item["tags"]).Concat(inheritedTags)
                    .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

                var author = item["author"];
                if (author is JObject authorJson)
                {
                    entry.Author = authorJson["displayName"]?.ToString() ?? "";
                    entry.AuthorLogin = authorJson["githubLogin"]?.ToString() ?? "";
                }
                else if (author is not null)
                {
                    entry.Author = author.ToString();
                }

                if (string.IsNullOrEmpty(entry.Author))
                    entry.Author = entry.AuthorLogin;

                ValidateEntry(entry);
                result.Entries.Add(entry);
            }
        }

        // ── 校验 ──────────────────────────────────────────────

        /// <summary>
        /// 条目级校验。核心是三条防冒充：
        ///   1. manifestUrl 与 repository 属于同一仓库；
        ///   2. packageUrl 指向该仓库自己的 Release 附件；
        ///   3. Release tag 与 version 一致，且 sha256 为 64 位 hex。
        /// </summary>
        public static void ValidateEntry(ExtMarketEntry entry)
        {
            if (!ExtManifest.IsValidId(entry.Id))
            {
                entry.Error = "id 非法（小写 ASCII，2–64 位）";
                return;
            }
            if (string.IsNullOrWhiteSpace(entry.Name))
                entry.Name = entry.Id;
            if (string.IsNullOrWhiteSpace(entry.Description))
            {
                entry.Error = "缺少 description";
                return;
            }
            if (string.IsNullOrWhiteSpace(entry.Author) && string.IsNullOrWhiteSpace(entry.AuthorLogin))
            {
                entry.Error = "缺少 author（displayName 或 githubLogin）";
                return;
            }
            if (!ExtManifest.IsValidVersion(entry.Version))
            {
                entry.Error = "version 不符合版本号格式";
                return;
            }
            if (!string.Equals(entry.Level, "L0", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(entry.Level, "L1", StringComparison.OrdinalIgnoreCase))
            {
                entry.Error = "level 只能是 L0 / L1";
                return;
            }

            var repository = ParseGitHubRepo(entry.Repository);
            if (repository is null)
            {
                entry.Error = "repository 必须是 https://github.com/<owner>/<repo>";
                return;
            }

            var manifestRepo = ParseRawRepo(entry.ManifestUrl);
            if (manifestRepo is not null && !manifestRepo.Equals(repository))
            {
                entry.Error = "manifestUrl 与 repository 不属于同一仓库";
                return;
            }

            if (entry.Source == "topic")
            {
                // 兜底路径拿不到 Release 摘要，只能只读展示
                entry.Installable = false;
                entry.Note = "索引不可用，本条仅可查看（缺少校验值）";
                return;
            }

            if (string.IsNullOrWhiteSpace(entry.PackageUrl))
            {
                entry.Error = "缺少 packageUrl";
                return;
            }

            var release = ParseReleaseAsset(entry.PackageUrl);
            if (release is null)
            {
                entry.Error = "packageUrl 必须指向 GitHub Release 附件（/releases/download/{tag}/...）";
                return;
            }
            if (!release.Repo.Equals(repository))
            {
                entry.Error = "packageUrl 不属于 repository 所指仓库";
                return;
            }
            if (!TagMatchesVersion(release.Tag, entry.Version))
            {
                entry.Error = $"Release tag（{release.Tag}）与 version（{entry.Version}）不一致";
                return;
            }
            if (string.IsNullOrWhiteSpace(entry.Sha256) || !Sha256Regex.IsMatch(entry.Sha256.Trim()))
            {
                entry.Error = "sha256 必须是 64 位十六进制";
                return;
            }
            entry.Sha256 = entry.Sha256.Trim().ToLowerInvariant();
        }

        /// <summary>tag 与 version 比对：允许 GitHub 常见的 v 前缀。</summary>
        public static bool TagMatchesVersion(string tag, string version)
        {
            if (string.IsNullOrWhiteSpace(tag) || string.IsNullOrWhiteSpace(version)) return false;
            string normalized = tag.Trim().TrimStart('v', 'V');
            return string.Equals(normalized, version.Trim(), StringComparison.OrdinalIgnoreCase);
        }

        // ── Topic 兜底 ────────────────────────────────────────

        /// <summary>
        /// 索引不可用时的兜底：Search API 找 Topic 仓库 → 逐仓库抓根 plugin.json → 走包内清单校验。
        /// 拿不到 Release 摘要，因此条目只读（Installable=false）。
        /// </summary>
        public static void DiscoverTopic(ExtMarketResult result, string topic = Topic)
        {
            var repositories = new List<(string FullName, string Branch)>();
            try
            {
                for (int page = 1; page <= TopicMaxPages; page++)
                {
                    var response = ModGitHub.Get(
                        $"https://api.github.com/search/repositories?q=topic:{topic}&sort=updated&order=desc" +
                        $"&per_page={TopicPerPage}&page={page}",
                        ModGitHub.AcceptJson, apiHeaders: true);
                    if (!response.IsSuccess)
                    {
                        result.Errors.Add($"Topic 搜索失败：HTTP {(int)response.Status}");
                        break;
                    }

                    var root = JObject.Parse(response.Body);
                    var items = root["items"] as JArray;
                    if (items is null || items.Count == 0) break;

                    foreach (var token in items)
                    {
                        if (token is not JObject item) continue;
                        string fullName = item["full_name"]?.ToString() ?? "";
                        string branch = item["default_branch"]?.ToString() ?? "main";
                        bool archived = item["archived"]?.ToObject<bool>() ?? false;
                        bool fork = item["fork"]?.ToObject<bool>() ?? false;
                        if (string.IsNullOrEmpty(fullName) || archived || fork) continue;
                        repositories.Add((fullName, branch));
                    }

                    if (items.Count < TopicPerPage) break;
                }
            }
            catch (GitHubRateLimitException ex)
            {
                result.RateLimited = true;
                result.RateLimitReset = ex.ResetAt;
                result.Errors.Add(ex.Message);
                return;
            }
            catch (Exception ex)
            {
                result.Errors.Add("Topic 搜索异常：" + ex.Message);
                return;
            }

            result.SourceLabel = repositories.Count == 0 ? "Topic（无结果）" : "Topic 兜底";

            var fetched = new List<ExtMarketEntry>();
            var sync = new object();
            int skipped = 0;

            Parallel.ForEach(repositories, new ParallelOptions { MaxDegreeOfParallelism = ManifestParallelism }, repo =>
            {
                try
                {
                    string manifestUrl =
                        $"https://raw.githubusercontent.com/{repo.FullName}/refs/heads/{repo.Branch}/{ManifestFileName}";
                    var response = ModGitHub.Get(manifestUrl, ModGitHub.AcceptRaw);
                    if (response.Status == System.Net.HttpStatusCode.NotFound) return;
                    response.EnsureSuccess();

                    var manifest = ExtManifest.Parse(response.Body, out string error);
                    if (manifest is null)
                    {
                        // Topic 是公开标签，会混入别的启动器生态的 plugin.json。
                        // 这类「不是 pcl-next 清单」的仓库静默跳过，只计数，不污染错误列表。
                        lock (sync) skipped += 1;
                        Logger.Info($"[ExtMarket] 跳过非 pcl-next 清单：{repo.FullName}（{error}）");
                        return;
                    }

                    var entry = new ExtMarketEntry
                    {
                        Id = manifest.Id,
                        Name = manifest.Name,
                        Description = manifest.Description,
                        Author = repo.FullName.Split('/')[0],
                        AuthorLogin = repo.FullName.Split('/')[0],
                        Repository = "https://github.com/" + repo.FullName,
                        ManifestUrl = manifestUrl,
                        Level = manifest.Level,
                        Version = manifest.Version,
                        Source = "topic"
                    };
                    ValidateEntry(entry);
                    lock (sync) fetched.Add(entry);
                }
                catch (Exception ex)
                {
                    lock (sync) result.Errors.Add($"{repo.FullName}：{ex.GetType().Name} {ex.Message}");
                }
            });

            if (skipped > 0)
                result.Errors.Add($"{skipped} 个 Topic 仓库的根清单不属于 pcl-next 扩展，已跳过");

            result.Entries.AddRange(fetched);
        }

        // ── 地址解析 ──────────────────────────────────────────

        public sealed class RepoRef
        {
            public string Owner = "";
            public string Name = "";
            public bool Equals(RepoRef other)
                => other is not null
                   && string.Equals(Owner, other.Owner, StringComparison.OrdinalIgnoreCase)
                   && string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);
            public override string ToString() => Owner + "/" + Name;
        }

        public sealed class ReleaseRef
        {
            public RepoRef Repo;
            public string Tag = "";
        }

        public static RepoRef ParseGitHubRepo(string url)
            => MatchRepo(GitHubRepoRegex, url);

        public static RepoRef ParseRawRepo(string url)
            => MatchRepo(RawManifestRegex, url);

        public static ReleaseRef ParseReleaseAsset(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            var match = ReleaseAssetRegex.Match(url.Trim());
            if (!match.Success) return null;
            return new ReleaseRef
            {
                Repo = new RepoRef
                {
                    Owner = match.Groups["owner"].Value,
                    Name = match.Groups["name"].Value
                },
                Tag = match.Groups["tag"].Value
            };
        }

        private static RepoRef MatchRepo(Regex regex, string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return null;
            var match = regex.Match(url.Trim());
            if (!match.Success) return null;
            return new RepoRef
            {
                Owner = match.Groups["owner"].Value,
                Name = match.Groups["name"].Value
            };
        }

        private static List<string> ReadStringArray(JToken token)
        {
            if (token is not JArray array) return new List<string>();
            return array.Where(item => item.Type == JTokenType.String)
                .Select(item => item.ToString().Trim())
                .Where(item => item.Length > 0)
                .ToList();
        }

        private static string FirstNonEmpty(params string[] values)
            => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
    }
}
