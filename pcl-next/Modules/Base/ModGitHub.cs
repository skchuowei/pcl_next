using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MeloongCore;

namespace PCL
{
    /// <summary>
    /// GitHub 限流异常。携带 <c>X-RateLimit-Reset</c> 解析出的重置时刻，供 UI 提示「几点后恢复」。
    /// </summary>
    internal sealed class GitHubRateLimitException : Exception
    {
        public readonly DateTimeOffset? ResetAt;

        public GitHubRateLimitException(DateTimeOffset? resetAt)
            : base(resetAt is null
                ? "GitHub 请求被限流（未返回 X-RateLimit-Reset），请稍后再试。"
                : "GitHub 请求被限流，配额将于 " + resetAt.Value.ToLocalTime().ToString("HH:mm") + " 重置。")
        {
            ResetAt = resetAt;
        }
    }

    /// <summary>
    /// 通用 GitHub 请求层（扩展市场 E4 阶段 1）。提供三件现有网络代码没有的能力：
    ///   1. 候选 URL 轮询——官方直连失败后依次尝试镜像，逐候选独立超时；
    ///   2. 限流分类——429 / 403 + X-RateLimit-Remaining: 0 抛 <see cref="GitHubRateLimitException"/>；
    ///   3. 带 TTL 的文本缓存——正常路径命中缓存直接返回，远端失败时回退旧缓存并标记 Stale。
    ///
    /// 安全边界：
    ///   - <c>api.github.com</c> 永不镜像（加速站不支持 API，且会把请求体/响应经第三方）；
    ///   - <see cref="Token"/> 非空时**禁用全部镜像**，避免 Bearer 令牌被加速站看到。
    ///
    /// 本类方法是**同步阻塞**的（与 ModNet 风格一致），调用方必须置于后台线程，
    /// 不要在 UI 线程直接调用：候选 × 超时会线性叠加。
    /// </summary>
    internal static class ModGitHub
    {
        public const string AcceptJson = "application/vnd.github+json";
        public const string AcceptRaw = "application/vnd.github.raw+json";
        public const string ApiVersion = "2022-11-28";

        /// <summary>单候选默认超时（毫秒）。</summary>
        public const int DefaultTimeoutMs = 15000;
        /// <summary>默认响应体上限（1 MB），与 GitHub manifest 的体量匹配。</summary>
        public const int DefaultMaxBytes = 1024 * 1024;
        /// <summary>releases 列表这类大响应用的上限。</summary>
        public const int LargeMaxBytes = 4 * 1024 * 1024;
        /// <summary>扩展包（.pclnx）下载上限：32 MB，超过即判定异常包。</summary>
        public const int PackageMaxBytes = 32 * 1024 * 1024;

        /// <summary>
        /// 可选访问令牌。空串表示匿名（60 次/小时，Search 10 次/分钟）。
        /// 由设置项 <c>ToolGitHubToken</c> 提供，<see cref="EnsureConfig"/> 在首次请求时读入。
        /// </summary>
        public static string Token = "";

        /// <summary>配置是否已从设置项读入；设置页保存后调用 <see cref="ReloadConfig"/> 让它重新读。</summary>
        private static bool _configLoaded;

        /// <summary>是否禁用全部镜像（设置项 <c>ToolGitHubDirect</c>）。</summary>
        private static bool _direct;

        /// <summary>当前生效的镜像前缀；设置项 <c>ToolGitHubMirror</c> 非空时替换内置列表。</summary>
        private static string[] _mirrorPrefixes;

        /// <summary>单候选超时（毫秒），来自设置项 <c>ToolGitHubTimeout</c>（秒）。</summary>
        private static int _timeoutMs = DefaultTimeoutMs;

        /// <summary>
        /// 镜像前缀。只叠加在原 URL 前面（<c>https://gh-proxy.com/https://github.com/...</c>）。
        /// 顺序按 2026-11-15 本机实测延迟排（raw 抓取 300 B 级文件）：
        /// gh-proxy.com ≈1.1 s、ghfast.top ≈1.7 s、ghproxy.net ≈6.7 s；
        /// 慢的排最后，避免正常请求被慢源拖住。
        /// </summary>
        private static readonly string[] MirrorPrefixes =
        {
            "https://gh-proxy.com/",
            "https://ghfast.top/",
            "https://ghproxy.net/"
        };

        /// <summary>可走镜像的域名。API 主机不在其中。</summary>
        private static readonly string[] MirrorableHosts =
        {
            "raw.githubusercontent.com",
            "github.com",
            "objects.githubusercontent.com",
            "codeload.github.com"
        };

        private static readonly HttpClient Client = CreateClient();

        /// <summary>把设置页里的 GitHub 访问项读进静态配置（只读一次，改设置后调 <see cref="ReloadConfig"/>）。</summary>
        private static void EnsureConfig()
        {
            if (_configLoaded)
                return;
            _configLoaded = true;
            try
            {
                Token = (Settings.Get<string>("ToolGitHubToken") ?? "").Trim();
                _direct = Settings.Get<bool>("ToolGitHubDirect");
                _timeoutMs = DefaultTimeoutMs;
                int seconds = Settings.Get<int>("ToolGitHubTimeout");
                if (seconds >= 5 && seconds <= 120)
                    _timeoutMs = seconds * 1000;
                string custom = (Settings.Get<string>("ToolGitHubMirror") ?? "").Trim();
                _mirrorPrefixes = MirrorPrefixes;
                if (!string.IsNullOrEmpty(custom))
                {
                    var list = custom.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries)
                        .Select(item => item.Trim())
                        .Where(item => item.Length > 0)
                        .Select(item => item.EndsWith("/", StringComparison.Ordinal) ? item : item + "/")
                        .ToArray();
                    if (list.Length > 0)
                        _mirrorPrefixes = list;
                }
                Logger.Info($"[GitHub] 访问配置：令牌 {(string.IsNullOrEmpty(Token) ? "未配置" : "已配置")}，" +
                            $"镜像 {(_direct ? "已关闭（直连）" : string.Join("、", _mirrorPrefixes))}，单候选超时 {_timeoutMs} ms");
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[GitHub] 读取 GitHub 访问设置失败，沿用默认配置");
            }
        }

        /// <summary>设置页保存后调用：下次请求重新读取令牌 / 镜像 / 超时。</summary>
        public static void ReloadConfig()
        {
            _configLoaded = false;
        }

        /// <summary>缓存根目录。点开头目录会被 ExtStore 的包扫描跳过，不会误判为扩展。</summary>
        public static string CacheDir => ExtStore.RootDir + @".cache\github\";

        public static string UserAgent => "PCL-Next/" + ModBase.VersionBaseName;

        /// <summary>一次请求的结果。Body 恒不为 null（无响应体时为空串）。</summary>
        public sealed class Response
        {
            public HttpStatusCode Status;
            public string Body = "";
            public Dictionary<string, string> Headers = new Dictionary<string, string>();

            public bool IsSuccess => (int)Status is >= 200 and < 300;

            public void EnsureSuccess()
            {
                if (IsSuccess) return;
                throw new HttpRequestException($"GitHub 请求失败：HTTP {(int)Status} {Status}。");
            }

            public string GetHeader(string name)
                => Headers.TryGetValue(name.ToLowerInvariant(), out var value) ? value : null;
        }

        // ── 请求 ──────────────────────────────────────────────

        /// <summary>
        /// 发起一次 GET，按候选列表轮询：成功即返回，非成功且非最后一候选则换下一个。
        /// 404 立即返回（内容不存在，换镜像也是同一个结果，继续轮询只会拖到超时被上层误判成网络失败）。
        /// </summary>
        public static Response Get(string url, string accept,
            int timeoutMs = DefaultTimeoutMs, bool apiHeaders = false, int maxBytes = DefaultMaxBytes)
        {
            EnsureConfig();
            if (timeoutMs == DefaultTimeoutMs)
                timeoutMs = _timeoutMs;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new ArgumentException("请求地址必须是 http(s) 绝对地址：" + url, nameof(url));

            var candidates = BuildCandidates(uri);
            Exception lastError = null;

            for (int index = 0; index < candidates.Count; index++)
            {
                bool isLast = index == candidates.Count - 1;
                try
                {
                    var result = SendOnce(candidates[index], accept, timeoutMs, apiHeaders, maxBytes);
                    if (result.IsSuccess || result.Status == HttpStatusCode.NotFound || isLast) return result;
                }
                catch (GitHubRateLimitException)
                {
                    // 限流是全局状态，换镜像没有意义，直接上抛
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (isLast) throw;
                    Logger.Info($"[GitHub] 候选失败，换下一个源：{SanitizeUrl(candidates[index])}（{ex.GetType().Name}）");
                }
            }

            throw lastError ?? new HttpRequestException("GitHub 请求失败（无可用候选）。");
        }

        /// <summary>
        /// 带 TTL 的文本获取：
        ///   - 缓存年龄 ≤ ttl → 直接返回（FromCache）；
        ///   - 否则请求远端，成功写缓存；
        ///   - 远端失败但有旧缓存 → 返回旧缓存并置 <paramref name="stale"/>=true；
        ///   - 404 → 返回 null；其余失败且无缓存 → 抛异常。
        /// </summary>
        public static string GetTextCached(string url, string accept, TimeSpan ttl, out bool stale,
            int maxBytes = DefaultMaxBytes, int timeoutMs = DefaultTimeoutMs, bool apiHeaders = false)
        {
            stale = false;
            string cachePath = CachePath(url);

            if (TryReadCache(cachePath, ttl, out var cached))
            {
                Logger.Info($"[GitHub] 命中缓存（{ttl.TotalMinutes:F0} 分钟内）：{SanitizeUrl(url)}");
                return cached;
            }

            try
            {
                var response = Get(url, accept, timeoutMs, apiHeaders, maxBytes);
                if (response.Status == HttpStatusCode.NotFound) return null;
                response.EnsureSuccess();
                WriteCache(cachePath, response.Body);
                return response.Body;
            }
            catch (GitHubRateLimitException)
            {
                throw;
            }
            catch (Exception ex)
            {
                if (TryReadCache(cachePath, TimeSpan.MaxValue, out var old))
                {
                    stale = true;
                    Logger.Warn(ex, $"GitHub 请求失败，回退到旧缓存：{SanitizeUrl(url)}");
                    return old;
                }
                throw;
            }
        }

        private static Response SendOnce(string url, string accept, int timeoutMs, bool apiHeaders, int maxBytes)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept", accept);
            if (apiHeaders)
                request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", ApiVersion);
            if (!string.IsNullOrWhiteSpace(Token))
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token.Trim());

            using var cts = new CancellationTokenSource(timeoutMs);
            using var response = Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .GetAwaiter().GetResult();

            var headers = CollectHeaders(response);
            ThrowIfRateLimited(response, headers);

            string body = "";
            if (response.Content is not null)
            {
                var length = response.Content.Headers.ContentLength;
                if (length.HasValue && length.Value > maxBytes)
                    throw new InvalidDataException($"响应体 {length.Value} 字节，超过上限 {maxBytes} 字节：{SanitizeUrl(url)}");

                using var stream = response.Content.ReadAsStreamAsync(cts.Token).GetAwaiter().GetResult();
                body = ReadLimitedText(stream, maxBytes, url);
            }

            return new Response { Status = response.StatusCode, Body = body, Headers = headers };
        }

        /// <summary>
        /// 二进制下载（扩展包 / Release 附件）。候选轮询、限流判定与 <see cref="Get"/> 一致，
        /// 但不做文本解码——Release 附件是 zip，按 UTF-8 读会把内容破坏。
        /// </summary>
        public static byte[] GetBytes(string url,
            int timeoutMs = DefaultTimeoutMs, int maxBytes = PackageMaxBytes)
        {
            EnsureConfig();
            if (timeoutMs == DefaultTimeoutMs)
                timeoutMs = _timeoutMs;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new ArgumentException("请求地址必须是 http(s) 绝对地址：" + url, nameof(url));

            var candidates = BuildCandidates(uri);
            Exception lastError = null;

            for (int index = 0; index < candidates.Count; index++)
            {
                bool isLast = index == candidates.Count - 1;
                try
                {
                    return SendOnceBytes(candidates[index], timeoutMs, maxBytes);
                }
                catch (GitHubRateLimitException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (isLast) throw;
                    Logger.Info($"[GitHub] 下载候选失败，换下一个源：{SanitizeUrl(candidates[index])}（{ex.GetType().Name}）");
                }
            }

            throw lastError ?? new HttpRequestException("下载失败（无可用候选）。");
        }

        private static byte[] SendOnceBytes(string url, int timeoutMs, int maxBytes)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "application/octet-stream");
            if (!string.IsNullOrWhiteSpace(Token))
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token.Trim());

            using var cts = new CancellationTokenSource(timeoutMs);
            using var response = Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .GetAwaiter().GetResult();

            var headers = CollectHeaders(response);
            ThrowIfRateLimited(response, headers);

            if (!((int)response.StatusCode is >= 200 and < 300))
                throw new HttpRequestException($"下载失败：HTTP {(int)response.StatusCode} {response.StatusCode}（{SanitizeUrl(url)}）");

            var length = response.Content.Headers.ContentLength;
            if (length.HasValue && length.Value > maxBytes)
                throw new InvalidDataException($"附件 {length.Value} 字节，超过上限 {maxBytes} 字节");

            using var stream = response.Content.ReadAsStreamAsync(cts.Token).GetAwaiter().GetResult();
            using var output = new MemoryStream();
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > maxBytes)
                    throw new InvalidDataException($"附件超过上限 {maxBytes} 字节");
                output.Write(buffer, 0, read);
            }
            return output.ToArray();
        }

        /// <summary>
        /// 流式下载到文件（联机模块这类几十 MB 的大附件用）。候选轮询与限流判定同 <see cref="GetBytes"/>，
        /// 但边收边写盘，并通过 <paramref name="onProgress"/> 回报（已收字节, 总字节，总字节未知时为 -1）。
        /// 先写 <c>&lt;target&gt;.part</c>，收完再改名，避免中途失败留下半截文件被当成完整包。
        /// </summary>
        /// <param name="timeoutMs">**单个候选**的超时，不是总时长；总时长由 <paramref name="ct"/> 控制。</param>
        public static async Task GetFileAsync(string url, string target, Action<long, long> onProgress = null,
            int timeoutMs = DefaultTimeoutMs, int maxBytes = PackageMaxBytes, CancellationToken ct = default)
        {
            EnsureConfig();
            if (timeoutMs == DefaultTimeoutMs)
                timeoutMs = _timeoutMs;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                throw new ArgumentException("下载地址必须是 http(s) 绝对地址：" + url, nameof(url));

            var candidates = BuildCandidates(uri);
            Exception lastError = null;

            for (int index = 0; index < candidates.Count; index++)
            {
                bool isLast = index == candidates.Count - 1;
                try
                {
                    await DownloadOnceAsync(candidates[index], target, onProgress, timeoutMs, maxBytes, ct)
                        .ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException)
                {
                    // 用户取消就直接退出，别再换源；单候选超时（ct 未取消）才换下一个
                    if (ct.IsCancellationRequested) throw;
                    lastError = new TimeoutException($"候选 {timeoutMs} ms 内没有响应：{SanitizeUrl(candidates[index])}");
                    if (isLast) throw lastError;
                    Logger.Info($"[GitHub] 下载候选超时，换下一个源：{SanitizeUrl(candidates[index])}");
                }
                catch (GitHubRateLimitException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (isLast) throw;
                    Logger.Info($"[GitHub] 下载候选失败，换下一个源：{SanitizeUrl(candidates[index])}（{ex.GetType().Name}）");
                }
            }

            throw lastError ?? new HttpRequestException("下载失败（无可用候选）。");
        }

        private static async Task DownloadOnceAsync(string url, string target, Action<long, long> onProgress,
            int timeoutMs, int maxBytes, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("Accept", "application/octet-stream");
            if (!string.IsNullOrWhiteSpace(Token))
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Token.Trim());

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);

            using var response = await Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);

            var headers = CollectHeaders(response);
            ThrowIfRateLimited(response, headers);

            if (!((int)response.StatusCode is >= 200 and < 300))
                throw new HttpRequestException($"下载失败：HTTP {(int)response.StatusCode} {response.StatusCode}（{SanitizeUrl(url)}）");

            long total = response.Content.Headers.ContentLength ?? -1;
            if (total > maxBytes)
                throw new InvalidDataException($"附件 {total} 字节，超过上限 {maxBytes} 字节");

            DirectoryUtils.Create(Path.GetDirectoryName(target));
            string part = target + ".part";
            try
            {
                using (var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
                using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, false))
                {
                    var buffer = new byte[81920];
                    long received = 0;
                    while (true)
                    {
                        int count = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), cts.Token).ConfigureAwait(false);
                        if (count <= 0) break;
                        received += count;
                        if (received > maxBytes)
                            throw new InvalidDataException($"附件超过上限 {maxBytes} 字节");
                        await file.WriteAsync(buffer.AsMemory(0, count), cts.Token).ConfigureAwait(false);
                        onProgress?.Invoke(received, total);
                    }
                    await file.FlushAsync(cts.Token).ConfigureAwait(false);
                }
                File.Move(part, target, true);
            }
            catch
            {
                try { if (File.Exists(part)) File.Delete(part); } catch { /* 忽略清理失败 */ }
                throw;
            }
        }

        private static void ThrowIfRateLimited(HttpResponseMessage response, Dictionary<string, string> headers)
        {
            int status = (int)response.StatusCode;
            string remaining = headers.TryGetValue("x-ratelimit-remaining", out var value) ? value : null;

            if (status == 429 || (status == 403 && string.Equals(remaining, "0", StringComparison.Ordinal)))
                throw new GitHubRateLimitException(ReadReset(headers));
        }

        private static DateTimeOffset? ReadReset(Dictionary<string, string> headers)
        {
            if (headers.TryGetValue("x-ratelimit-reset", out var raw) &&
                long.TryParse(raw, out var seconds) && seconds > 0)
                return DateTimeOffset.FromUnixTimeSeconds(seconds);
            return null;
        }

        private static Dictionary<string, string> CollectHeaders(HttpResponseMessage response)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in response.Headers)
                result[header.Key.ToLowerInvariant()] = header.Value.FirstOrDefault() ?? "";
            foreach (var header in response.Content.Headers)
                result[header.Key.ToLowerInvariant()] = header.Value.FirstOrDefault() ?? "";
            return result;
        }

        private static string ReadLimitedText(Stream stream, int maxBytes, string url)
        {
            var output = new MemoryStream();
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > maxBytes)
                    throw new InvalidDataException($"响应体超过上限 {maxBytes} 字节：{SanitizeUrl(url)}");
                output.Write(buffer, 0, read);
            }
            return Encoding.UTF8.GetString(output.ToArray());
        }

        // ── 候选 ──────────────────────────────────────────────

        /// <summary>原始地址在前，镜像依次在后。不可镜像的主机或已配置令牌时只返回原始地址。</summary>
        public static IReadOnlyList<string> BuildCandidates(Uri uri)
        {
            EnsureConfig();
            var list = new List<string> { uri.ToString() };
            if (!IsMirrorableHost(uri.Host) || !string.IsNullOrWhiteSpace(Token) || _direct) return list;

            var target = uri.ToString();
            foreach (var prefix in _mirrorPrefixes ?? MirrorPrefixes)
                list.Add(prefix + target);
            return list;
        }

        private static bool IsMirrorableHost(string host)
        {
            if (string.IsNullOrEmpty(host)) return false;
            return MirrorableHosts.Any(item => host.Equals(item, StringComparison.OrdinalIgnoreCase));
        }

        // ── 缓存 ──────────────────────────────────────────────

        public static string CachePath(string url)
        {
            var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url))).ToLowerInvariant();
            return CacheDir + digest + ".txt";
        }

        private static bool TryReadCache(string path, TimeSpan maxAge, out string body)
        {
            body = null;
            try
            {
                if (!FileUtils.Exists(path)) return false;
                if (maxAge != TimeSpan.MaxValue)
                {
                    var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(path);
                    if (age > maxAge) return false;
                }
                body = File.ReadAllText(path, Encoding.UTF8);
                return true;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "读取 GitHub 缓存失败，按未命中处理：" + path);
                return false;
            }
        }

        private static void WriteCache(string path, string body)
        {
            try
            {
                DirectoryUtils.Create(Path.GetDirectoryName(path));
                // 先写临时文件再替换，避免写一半的缓存被下次命中
                string temp = path + ".tmp";
                File.WriteAllText(temp, body, new UTF8Encoding(false));
                File.Move(temp, path, true);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "写入 GitHub 缓存失败（不影响本次结果）：" + path);
            }
        }

        /// <summary>清空缓存（市场页「刷新」可选调用）。</summary>
        public static void ClearCache()
        {
            try
            {
                if (DirectoryUtils.Exists(CacheDir))
                    DirectoryUtils.Delete(CacheDir, toRecycleBin: false);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "清空 GitHub 缓存失败：" + CacheDir);
            }
        }

        private static HttpClient CreateClient()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = true
            };
            // 超时由每次请求的 CancellationTokenSource 控制，这里不设总体超时
            return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }

        /// <summary>日志里隐去可能带令牌的查询串（当前不用，防以后误加 ?token=）。</summary>
        private static string SanitizeUrl(string url)
        {
            int query = url.IndexOf('?');
            return query < 0 ? url : url.Substring(0, query) + "?…";
        }
    }

    /// <summary>
    /// 请求层自检（阶段 1 验证用，<c>--gh-test</c> 触发，跑完即退出）。
    /// 覆盖：匿名配额读取、Topic 搜索、raw manifest、404 语义、TTL 缓存命中。
    /// 限流异常分支无法在真实令牌下构造，自检报告会标注「未验证」。
    /// </summary>
    internal static class ModGitHubSelfTest
    {
        public static void Run()
        {
            var lines = new List<string>();

            void Report(string text)
            {
                lines.Add(text);
                Logger.Info("[GhTest] " + text);
            }

            try
            {
                // 1) 匿名配额：能读到 X-RateLimit-Remaining 说明头解析正常
                var rate = ModGitHub.Get("https://api.github.com/rate_limit", ModGitHub.AcceptJson, apiHeaders: true);
                Report($"rate_limit → HTTP {(int)rate.Status}；remaining={rate.GetHeader("x-ratelimit-remaining")}；" +
                       $"search 剩余={ReadSearchRemaining(rate.Body)}");

                // 2) Topic 搜索 → 逐仓库 raw manifest（完整发现链路）
                var search = ModGitHub.Get(
                    "https://api.github.com/search/repositories?q=topic:pclnexplugin&sort=updated&order=desc&per_page=1",
                    ModGitHub.AcceptJson, apiHeaders: true);
                Report($"topic 搜索 → HTTP {(int)search.Status}；body={search.Body.Length} 字节");

                if (search.IsSuccess && search.Body.Length > 2)
                {
                    var root = Newtonsoft.Json.Linq.JObject.Parse(search.Body);
                    var items = root["items"];
                    if (items is Newtonsoft.Json.Linq.JArray array && array.Count > 0)
                    {
                        var item = (Newtonsoft.Json.Linq.JObject)array[0];
                        string fullName = item["full_name"]?.ToString() ?? "";
                        string branch = item["default_branch"]?.ToString();
                        string manifestUrl =
                            $"https://raw.githubusercontent.com/{fullName}/refs/heads/{branch}/manifest.json";
                        var raw = ModGitHub.Get(manifestUrl, ModGitHub.AcceptRaw);
                        Report($"raw manifest → HTTP {(int)raw.Status}；{raw.Body.Length} 字节；{manifestUrl}");

                        // 2b) 镜像直连：确认各加速前缀在本机可用（失败只记录，不中断）
                        foreach (var prefix in new[]
                                 {
                                     "https://gh-proxy.com/",
                                     "https://ghfast.top/",
                                     "https://ghproxy.net/"
                                 })
                        {
                            var beginMirror = DateTime.UtcNow;
                            try
                            {
                                var mirror = ModGitHub.Get(prefix + manifestUrl, ModGitHub.AcceptRaw);
                                Report($"镜像 {prefix} → HTTP {(int)mirror.Status}；" +
                                       $"{mirror.Body.Length} B；{(DateTime.UtcNow - beginMirror).TotalMilliseconds:F0} ms");
                            }
                            catch (Exception mirrorEx)
                            {
                                Report($"镜像 {prefix} 失败：" + mirrorEx.GetType().Name + "；" +
                                       $"{(DateTime.UtcNow - beginMirror).TotalMilliseconds:F0} ms");
                            }
                        }

                        // 3) TTL 缓存：同一地址第二次应命中缓存（耗时显著更短）
                        var begin = DateTime.UtcNow;
                        string first = ModGitHub.GetTextCached(manifestUrl, ModGitHub.AcceptRaw,
                            TimeSpan.FromMinutes(10), out bool stale1);
                        var firstCost = (DateTime.UtcNow - begin).TotalMilliseconds;
                        begin = DateTime.UtcNow;
                        string second = ModGitHub.GetTextCached(manifestUrl, ModGitHub.AcceptRaw,
                            TimeSpan.FromMinutes(10), out bool stale2);
                        var secondCost = (DateTime.UtcNow - begin).TotalMilliseconds;
                        Report($"缓存：第一次 {firstCost:F0} ms（stale={stale1}），" +
                               $"第二次 {secondCost:F0} ms（stale={stale2}），内容一致={first == second}");
                    }
                    else
                    {
                        Report("topic 搜索返回 0 条，跳过 raw manifest 验证");
                    }
                }

                // 4) 404 语义：不存在路径应返回 404 而不抛异常
                var missing = ModGitHub.Get(
                    "https://raw.githubusercontent.com/PCL-Next-Definitely-Not-Exist/none/refs/heads/main/manifest.json",
                    ModGitHub.AcceptRaw);
                Report($"404 语义 → HTTP {(int)missing.Status}（期望 404，且未抛异常）");

                // 5) 市场层：索引解析与三类防冒充校验
                var market = new ExtMarketResult();
                ExtMarket.LoadFromText(BuildSampleIndex(), "index", market);
                Report($"索引解析 → 条目 {market.Entries.Count()}；通过 {market.Valid.Count()}；拒绝 {market.Invalid.Count()}");
                foreach (var invalid in market.Invalid)
                    Report($"  拒绝 {invalid.Id}：{invalid.Error}");

                // 6) 真实索引：按 IndexUrl 端到端读一次（索引仓当前可能为空，只验证「取到 + 解析成功 + 不兜底」）
                var live = ExtMarket.Load();
                Report($"真实索引 → 来源「{live.SourceLabel}」；条目 {live.Entries.Count()}；" +
                       $"stale={live.Stale}；错误 {live.Errors.Count}");
                foreach (var error in live.Errors.Take(3))
                    Report("  索引错误：" + error);

                // 7) 兜底搜索：用已知有数据的 Topic 验证「搜索 → 逐仓库抓清单 → 404 跳过」不崩
                var fallback = new ExtMarketResult();
                ExtMarket.DiscoverTopic(fallback, "pclnexplugin");
                Report($"Topic 兜底（pclnexplugin）→ 仓库条目 {fallback.Entries.Count()}；" +
                       $"错误 {fallback.Errors.Count}；限流={fallback.RateLimited}");
                foreach (var error in fallback.Errors.Take(4))
                    Report("  兜底错误：" + error);

                Report("限流分支（429 / 403+remaining=0）未构造，未验证");
            }
            catch (Exception ex)
            {
                Report("自检异常：" + ex.GetType().Name + "：" + ex.Message);
            }
            finally
            {
                try
                {
                    DirectoryUtils.Create(Path.GetDirectoryName(SelfTestReportPath));
                    File.WriteAllText(SelfTestReportPath, string.Join(Environment.NewLine, lines),
                        new UTF8Encoding(false));
                }
                catch { }
                Logger.Info("[GhTest] 自检结束，报告写在 " + SelfTestReportPath);
            }
        }

        public static string SelfTestReportPath => Paths.Base + @"PCL\gh-self-test.txt";

        /// <summary>
        /// 构造测试索引：1 条合法 + 4 条应被拒（manifest 跨仓库 / 包跨仓库 / tag 不匹配 / 缺 sha256）。
        /// </summary>
        private static string BuildSampleIndex()
        {
            string repo = "https://github.com/example-owner/example-ext";
            string manifest = "https://raw.githubusercontent.com/example-owner/example-ext/refs/heads/main/plugin.json";
            string pkg = "https://github.com/example-owner/example-ext/releases/download/v1.2.0/example-ext.pclnx";
            string sha = new string('a', 64);

            string Entry(string id, string repository, string manifestUrl, string packageUrl, string version, string sha256)
                => $"{{\"id\":\"{id}\",\"name\":\"测试 {id}\",\"description\":\"测试条目\"," +
                   $"\"author\":{{\"displayName\":\"Example\",\"githubLogin\":\"example-owner\"}}," +
                   $"\"repository\":\"{repository}\",\"manifestUrl\":\"{manifestUrl}\"," +
                   $"\"level\":\"L0\",\"version\":\"{version}\",\"packageUrl\":\"{packageUrl}\"," +
                   $"\"sha256\":\"{sha256}\",\"updatedAt\":\"2026-11-15T00:00:00Z\",\"downloads\":42}}";

            var plugins = new[]
            {
                Entry("example.ok", repo, manifest, pkg, "1.2.0", sha),
                Entry("example.bad-manifest", repo,
                    "https://raw.githubusercontent.com/other-owner/other-ext/refs/heads/main/plugin.json", pkg, "1.2.0", sha),
                Entry("example.bad-package", repo, manifest,
                    "https://github.com/other-owner/other-ext/releases/download/v1.2.0/x.pclnx", "1.2.0", sha),
                Entry("example.bad-tag", repo, manifest, pkg, "1.3.0", sha),
                Entry("example.bad-sha", repo, manifest, pkg, "1.2.0", "abc")
            };

            return "{\"version\":1,\"name\":\"自检索引\",\"group\":\"自检\",\"generatedAt\":\"2026-11-15T00:00:00Z\"," +
                   "\"plugins\":[" + string.Join(",", plugins) + "]}";
        }

        private static string ReadSearchRemaining(string json)
        {
            try
            {
                var root = Newtonsoft.Json.Linq.JObject.Parse(json);
                return root["resources"]?["search"]?["remaining"]?.ToString() ?? "?";
            }
            catch
            {
                return "?";
            }
        }
    }
}
