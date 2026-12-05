using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MeloongCore;

namespace PCL
{

    /// <summary>支持的 DNS 服务商。</summary>
    public enum DdnsProviderKind
    {
        None,
        Cloudflare,
        Dnspod,
        Aliyun
    }

    /// <summary>一条 DDNS 配置。凭据来自环境变量或 <c>PCL\ipv6-ddns.json</c>，不进设置库。</summary>
    public sealed class DdnsConfig
    {
        /// <summary>服务商。</summary>
        public DdnsProviderKind Provider = DdnsProviderKind.None;
        /// <summary>完整记录名（如 <c>mc.example.com</c>）。</summary>
        public string RecordName = "";
        /// <summary>根域名（如 <c>example.com</c>）；DNSPod 与阿里云必需。</summary>
        public string ZoneName = "";
        /// <summary>Cloudflare 的 Zone ID；留空时按 <see cref="ZoneName"/> 自动查。</summary>
        public string ZoneId = "";
        /// <summary>Cloudflare API Token，或 DNSPod 的 <c>ID,Token</c> 组合。</summary>
        public string Token = "";
        /// <summary>阿里云 AccessKeyId。</summary>
        public string AccessKeyId = "";
        /// <summary>阿里云 AccessKeySecret。</summary>
        public string AccessKeySecret = "";
        /// <summary>TTL（秒）。0 表示交给服务商默认。</summary>
        public int Ttl;
        /// <summary>API 根地址覆写（仅联调用；为空则用官方地址）。</summary>
        public string ApiBase = "";

        /// <summary>配置是否足以发起更新。</summary>
        public bool IsUsable
        {
            get
            {
                if (Provider == DdnsProviderKind.None || string.IsNullOrWhiteSpace(RecordName))
                    return false;
                switch (Provider)
                {
                    case DdnsProviderKind.Cloudflare:
                        return !string.IsNullOrWhiteSpace(Token)
                               && (!string.IsNullOrWhiteSpace(ZoneId) || !string.IsNullOrWhiteSpace(ZoneName));
                    case DdnsProviderKind.Dnspod:
                        return !string.IsNullOrWhiteSpace(Token)
                               && !string.IsNullOrWhiteSpace(ZoneName);
                    case DdnsProviderKind.Aliyun:
                        return !string.IsNullOrWhiteSpace(AccessKeyId)
                               && !string.IsNullOrWhiteSpace(AccessKeySecret)
                               && !string.IsNullOrWhiteSpace(ZoneName);
                    default:
                        return false;
                }
            }
        }

        /// <summary>人读摘要，日志与自检共用（不含任何凭据）。</summary>
        public override string ToString()
        {
            return $"{Provider} / {RecordName} / zone={ZoneName} / ttl={Ttl}"
                   + (string.IsNullOrEmpty(ApiBase) ? "" : " / api=" + ApiBase);
        }
    }

    /// <summary>一次更新尝试的结果。</summary>
    public sealed class DdnsResult
    {
        /// <summary>是否成功（含「记录已经是这个地址、无需改动」）。</summary>
        public bool Ok;
        /// <summary>是否真的发了写请求；false 表示记录已是最新，跳过。</summary>
        public bool Changed;
        /// <summary>人读结论。</summary>
        public string Detail = "";

        public override string ToString()
        {
            return (Ok ? (Changed ? "已更新：" : "无需更新：") : "失败：") + Detail;
        }
    }

    /// <summary>
    /// IPv6 记录的 DDNS 自动更新（Phase 3）。
    /// <para>
    /// 家庭宽带的前缀会在重拨、光猫重启、运营商刷新委派时变化，地址一变，发出去的 AAAA 就指向一台不存在的机器。
    /// 本模块负责盯住「本机当前的发布地址」，一旦与已发布的不一致就改 DNS 记录。
    /// </para>
    /// <para>
    /// 三条设计约束：
    /// ① <b>不自己造轮子做定时轮询</b>——先挂 <see cref="NetworkChange.NetworkAddressChanged"/>，
    /// 地址一变立刻动手，定时器只做兜底（默认 3 分钟一次）；
    /// ② <b>失败必须退避</b>——DNS 服务商的限流很紧，失败后按 1→2→4→8 分钟退避，最长 10 分钟；
    /// ③ <b>幂等</b>——记录已经等于目标地址时直接跳过写请求，避免无谓的 API 调用。
    /// </para>
    /// </summary>
    public static class ModLinkDdns
    {

        #region 状态

        private static readonly object Gate = new object();
        private static DdnsConfig _config = new DdnsConfig();
        private static Timer _timer;
        private static bool _watching;
        private static int _busy;
        private static int _failures;
        private static DateTime _nextAttempt = DateTime.MinValue;

        /// <summary>当前生效的配置（不含凭据的副本可安全用于日志）。</summary>
        public static DdnsConfig Config
        {
            get { lock (Gate) return _config; }
        }

        /// <summary>最近一次发布的地址；空串表示还没成功发布过。</summary>
        public static string LastPublishedAddress { get; private set; } = "";

        /// <summary>最近一次成功发布的时刻。</summary>
        public static DateTime LastPublishedAt { get; private set; } = DateTime.MinValue;

        /// <summary>累计成功更新次数。</summary>
        public static int UpdateCount { get; private set; }

        /// <summary>最近一次错误（成功时清空）。</summary>
        public static string LastError { get; private set; } = "";

        /// <summary>是否正在自动盯梢。</summary>
        public static bool IsWatching
        {
            get { lock (Gate) return _watching; }
        }

        #endregion

        #region 配置加载

        /// <summary>配置文件路径：<c>PCL\ipv6-ddns.json</c>。</summary>
        public static string ConfigPath => Paths.Base + @"PCL\ipv6-ddns.json";

        /// <summary>
        /// 读配置：环境变量优先，其次本地 JSON。两者都没有返回不可用的空配置。
        /// 环境变量名：<c>PCL_DDNS_PROVIDER / _RECORD / _ZONE / _TOKEN / _AK_ID / _AK_SECRET / _TTL / _API_BASE</c>。
        /// </summary>
        public static DdnsConfig LoadConfig()
        {
            var config = new DdnsConfig();

            try
            {
                if (File.Exists(ConfigPath))
                {
                    using (JsonDocument doc = JsonDocument.Parse(File.ReadAllText(ConfigPath)))
                    {
                        JsonElement root = doc.RootElement;
                        config.Provider = ParseProvider(ReadString(root, "provider"));
                        config.RecordName = ReadString(root, "record");
                        config.ZoneName = ReadString(root, "zone");
                        config.ZoneId = ReadString(root, "zoneId");
                        config.Token = ReadString(root, "token");
                        config.AccessKeyId = ReadString(root, "accessKeyId");
                        config.AccessKeySecret = ReadString(root, "accessKeySecret");
                        config.Ttl = (int)ReadLong(root, "ttl");
                        config.ApiBase = ReadString(root, "apiBase");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "IPv6 DDNS：配置文件解析失败，忽略");
            }

            // 环境变量覆盖（方便联调与临时改配置，不必动文件）
            DdnsProviderKind envProvider = ParseProvider(Environment.GetEnvironmentVariable("PCL_DDNS_PROVIDER"));
            if (envProvider != DdnsProviderKind.None)
                config.Provider = envProvider;
            config.RecordName = FirstNonEmpty(Environment.GetEnvironmentVariable("PCL_DDNS_RECORD"), config.RecordName);
            config.ZoneName = FirstNonEmpty(Environment.GetEnvironmentVariable("PCL_DDNS_ZONE"), config.ZoneName);
            config.ZoneId = FirstNonEmpty(Environment.GetEnvironmentVariable("PCL_DDNS_ZONE_ID"), config.ZoneId);
            config.Token = FirstNonEmpty(Environment.GetEnvironmentVariable("PCL_DDNS_TOKEN"), config.Token);
            config.AccessKeyId = FirstNonEmpty(Environment.GetEnvironmentVariable("PCL_DDNS_AK_ID"), config.AccessKeyId);
            config.AccessKeySecret = FirstNonEmpty(Environment.GetEnvironmentVariable("PCL_DDNS_AK_SECRET"), config.AccessKeySecret);
            config.ApiBase = FirstNonEmpty(Environment.GetEnvironmentVariable("PCL_DDNS_API_BASE"), config.ApiBase);

            string ttlText = Environment.GetEnvironmentVariable("PCL_DDNS_TTL");
            if (int.TryParse(ttlText, out int ttl) && ttl > 0)
                config.Ttl = ttl;

            return config;
        }

        private static DdnsProviderKind ParseProvider(string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return DdnsProviderKind.None;
            switch (text.Trim().ToLowerInvariant())
            {
                case "cloudflare": return DdnsProviderKind.Cloudflare;
                case "dnspod": return DdnsProviderKind.Dnspod;
                case "aliyun":
                case "ali": return DdnsProviderKind.Aliyun;
                default: return DdnsProviderKind.None;
            }
        }

        private static string ReadString(JsonElement root, string name)
        {
            if (root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
                return value.GetString() ?? "";
            return "";
        }

        private static long ReadLong(JsonElement root, string name)
        {
            if (root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number
                && value.TryGetInt64(out long number))
                return number;
            return 0;
        }

        private static string FirstNonEmpty(string preferred, string fallback)
        {
            return string.IsNullOrWhiteSpace(preferred) ? fallback : preferred.Trim();
        }

        /// <summary>应用一份配置（不启动盯梢）。</summary>
        public static void Configure(DdnsConfig config)
        {
            lock (Gate)
                _config = config ?? new DdnsConfig();
            _failures = 0;
            _nextAttempt = DateTime.MinValue;
        }

        #endregion

        #region 自动盯梢

        /// <summary>
        /// 开始盯梢：地址变化立即更新，另有定时兜底。配置不可用或已关闭时直接返回 false。
        /// </summary>
        /// <param name="config">为 null 时自动 <see cref="LoadConfig"/>。</param>
        /// <param name="interval">兜底轮询间隔，默认 3 分钟。</param>
        public static bool StartWatching(DdnsConfig config = null, TimeSpan? interval = null)
        {
            DdnsConfig effective = config ?? LoadConfig();
            if (!effective.IsUsable)
            {
                Logger.Info("IPv6 DDNS：配置不完整，不启动自动更新");
                return false;
            }

            lock (Gate)
            {
                if (_watching)
                    return true;
                _config = effective;
                _watching = true;
            }

            try
            {
                NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "IPv6 DDNS：订阅网络变更失败，仅保留定时兜底");
            }

            TimeSpan period = interval ?? TimeSpan.FromMinutes(3);
            _timer = new Timer(_ => TriggerTick("定时"), null, TimeSpan.FromSeconds(2), period);
            Logger.Info($"IPv6 DDNS：已启动自动更新（{effective}，兜底间隔 {period.TotalMinutes:0.#} 分钟）");
            return true;
        }

        /// <summary>停止盯梢并释放订阅。</summary>
        public static void StopWatching()
        {
            lock (Gate)
            {
                if (!_watching)
                    return;
                _watching = false;
            }

            try
            {
                NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            }
            catch
            {
                // 已反订阅时忽略
            }

            Timer timer = _timer;
            _timer = null;
            try { timer?.Dispose(); } catch { /* 忽略 */ }
            Logger.Info("IPv6 DDNS：已停止自动更新");
        }

        private static void OnNetworkAddressChanged(object sender, EventArgs e)
        {
            // 事件在系统线程上触发且可能连发多次，这里只置位，真正干活交给 TriggerTick 的去重
            TriggerTick("网络变更");
        }

        private static void TriggerTick(string reason)
        {
            if (!IsWatching)
                return;
            if (DateTime.Now < _nextAttempt)
                return;
            // 同一时刻只允许一个更新流程，避免网络抖动时并发写同一记录
            if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
                return;

            Task.Run(async () =>
            {
                try
                {
                    await TickAsync(reason).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "IPv6 DDNS：自动更新流程异常");
                }
                finally
                {
                    Interlocked.Exchange(ref _busy, 0);
                }
            });
        }

        /// <summary>一次自动检查：取当前发布地址，与已发布地址不一致就更新。</summary>
        private static async Task TickAsync(string reason)
        {
            Ipv6AddressInfo best = ModLinkIpv6.Pick();
            if (best == null)
            {
                Logger.Info($"IPv6 DDNS（{reason}）：本机当前没有可发布的公网地址，跳过");
                return;
            }

            if (string.Equals(best.Address, LastPublishedAddress, StringComparison.OrdinalIgnoreCase))
            {
                Logger.Info($"IPv6 DDNS（{reason}）：地址未变（{best.Address}），跳过");
                _failures = 0;
                return;
            }

            DdnsResult result = await PublishAsync(best.Address).ConfigureAwait(false);
            Logger.Info($"IPv6 DDNS（{reason}）：{result}");

            if (result.Ok)
            {
                _failures = 0;
                _nextAttempt = DateTime.MinValue;
            }
            else
            {
                // 退避：1 → 2 → 4 → 8 → 10（封顶），避免在服务商限流时继续打
                _failures = Math.Min(_failures + 1, 5);
                int minutes = Math.Min(1 << (_failures - 1), 10);
                _nextAttempt = DateTime.Now.AddMinutes(minutes);
                Logger.Info($"IPv6 DDNS：{minutes} 分钟后重试");
            }
        }

        #endregion

        #region 发布

        /// <summary>
        /// 把指定地址写进 DNS 记录。记录已等于该地址时不发写请求。
        /// 同一时刻只允许一次调用（内部串行化）。
        /// </summary>
        public static async Task<DdnsResult> PublishAsync(string address, CancellationToken token = default)
        {
            DdnsConfig config = Config;
            if (!config.IsUsable)
                return new DdnsResult { Detail = "配置不完整（见 ipv6-ddns.json 或 PCL_DDNS_* 环境变量）" };

            IPAddress parsed;
            if (!IPAddress.TryParse(address, out parsed)
                || parsed.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
                return new DdnsResult { Detail = "地址不是合法 IPv6：" + address };

            byte[] bytes = parsed.GetAddressBytes();
            if ((bytes[0] & 0xE0) != 0x20)
                return new DdnsResult { Detail = "拒绝把非公网地址写进 DNS：" + address };

            try
            {
                DdnsResult result;
                switch (config.Provider)
                {
                    case DdnsProviderKind.Cloudflare:
                        result = await Cloudflare.PublishAsync(config, address, token).ConfigureAwait(false);
                        break;
                    case DdnsProviderKind.Dnspod:
                        result = await Dnspod.PublishAsync(config, address, token).ConfigureAwait(false);
                        break;
                    case DdnsProviderKind.Aliyun:
                        result = await Aliyun.PublishAsync(config, address, token).ConfigureAwait(false);
                        break;
                    default:
                        return new DdnsResult { Detail = "未指定服务商" };
                }

                if (result.Ok && result.Changed)
                {
                    LastPublishedAddress = address;
                    LastPublishedAt = DateTime.Now;
                    UpdateCount++;
                    LastError = "";
                }
                else if (result.Ok)
                {
                    // 记录本来就是这个地址，同样记为已发布，避免每轮都去比对
                    LastPublishedAddress = address;
                    if (LastPublishedAt == DateTime.MinValue)
                        LastPublishedAt = DateTime.Now;
                    LastError = "";
                }
                else
                {
                    LastError = result.Detail;
                }

                return result;
            }
            catch (OperationCanceledException)
            {
                return new DdnsResult { Detail = "请求被取消或超时" };
            }
            catch (Exception ex)
            {
                LastError = ex.GetType().Name + "：" + ex.Message;
                return new DdnsResult { Detail = LastError };
            }
        }

        #endregion

        #region 状态摘要

        /// <summary>多行摘要，供诊断面板与自检输出。</summary>
        public static string Describe()
        {
            var sb = new StringBuilder();
            DdnsConfig config = Config;
            sb.AppendLine($"服务商：{config.Provider}；记录：{(string.IsNullOrEmpty(config.RecordName) ? "(未配置)" : config.RecordName)}");
            sb.AppendLine($"配置可用：{config.IsUsable}；自动更新：{(IsWatching ? "运行中" : "未启动")}");
            sb.AppendLine($"已发布地址：{(string.IsNullOrEmpty(LastPublishedAddress) ? "(无)" : LastPublishedAddress)}");
            sb.AppendLine($"最近成功：{(LastPublishedAt == DateTime.MinValue ? "(从未)" : LastPublishedAt.ToString("yyyy-MM-dd HH:mm:ss"))}；累计 {UpdateCount} 次");
            sb.Append("最近错误：").AppendLine(string.IsNullOrEmpty(LastError) ? "(无)" : LastError);
            return sb.ToString().TrimEnd();
        }

        #endregion

        #region 内部：HTTP 工具

        private static HttpClient NewClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("pcl-next-ddns/1.0");
            return client;
        }

        private static string BaseOrDefault(DdnsConfig config, string fallback)
        {
            return string.IsNullOrWhiteSpace(config.ApiBase) ? fallback : config.ApiBase.TrimEnd('/');
        }

        private static string Trim(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            text = text.Replace("\r", " ").Replace("\n", " ").Trim();
            return text.Length <= 300 ? text : text.Substring(0, 300) + "…";
        }

        /// <summary>
        /// GET 并**连响应体一起返回**。不能用 <c>GetStringAsync</c>：它在 4xx/5xx 时直接抛
        /// <c>HttpRequestException</c>，把服务商给的具体原因（令牌无效、zone 不存在、限流）全丢了，
        /// 用户只能看到一句 "status code does not indicate success"。
        /// </summary>
        private static async Task<(int status, string body)> HttpGetAsync(HttpClient client, string url, CancellationToken token)
        {
            using (HttpResponseMessage response = await client.GetAsync(url, token).ConfigureAwait(false))
            {
                string body = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                return ((int)response.StatusCode, body);
            }
        }

        #endregion

        #region Cloudflare

        /// <summary>
        /// Cloudflare：Token 鉴权，先查 zone，再查 AAAA 记录，最后 PUT（存在）或 POST（不存在）。
        /// 不启用代理（proxied=false）——MC 走的是原始 TCP，橙云会直接把它挡掉。
        /// </summary>
        private static class Cloudflare
        {
            public static async Task<DdnsResult> PublishAsync(DdnsConfig config, string address, CancellationToken token)
            {
                string root = BaseOrDefault(config, "https://api.cloudflare.com/client/v4");
                using (HttpClient client = NewClient())
                {
                    client.DefaultRequestHeaders.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.Token);

                    string zoneId = config.ZoneId;
                    if (string.IsNullOrWhiteSpace(zoneId))
                    {
                        var (zoneStatus, zoneText) = await HttpGetAsync(client,
                            $"{root}/zones?name={Uri.EscapeDataString(config.ZoneName)}", token).ConfigureAwait(false);
                        if (zoneStatus < 200 || zoneStatus >= 300)
                            return new DdnsResult { Detail = $"查 zone 失败（HTTP {zoneStatus}）：{DescribeError(zoneText)}" };

                        zoneId = ReadFirstId(zoneText, out string zoneError);
                        if (string.IsNullOrEmpty(zoneId))
                            return new DdnsResult { Detail = "查 zone 失败：" + zoneError };
                    }

                    var (listStatus, listText) = await HttpGetAsync(client,
                        $"{root}/zones/{zoneId}/dns_records?type=AAAA&name={Uri.EscapeDataString(config.RecordName)}",
                        token).ConfigureAwait(false);
                    if (listStatus < 200 || listStatus >= 300)
                        return new DdnsResult { Detail = $"查记录失败（HTTP {listStatus}）：{DescribeError(listText)}" };

                    List<(string id, string content)> records = ReadRecords(listText, out string listError);
                    if (records == null)
                        return new DdnsResult { Detail = "查记录失败：" + listError };

                    if (records.Count > 0 && string.Equals(records[0].content, address, StringComparison.OrdinalIgnoreCase))
                        return new DdnsResult { Ok = true, Changed = false, Detail = $"记录已是 {address}" };

                    var body = new Dictionary<string, object>
                    {
                        ["type"] = "AAAA",
                        ["name"] = config.RecordName,
                        ["content"] = address,
                        ["proxied"] = false
                    };
                    if (config.Ttl > 0)
                        body["ttl"] = config.Ttl;

                    string json = JsonSerializer.Serialize(body);
                    HttpResponseMessage response;
                    if (records.Count > 0)
                    {
                        using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
                            response = await client.PutAsync(
                                $"{root}/zones/{zoneId}/dns_records/{records[0].id}", content, token).ConfigureAwait(false);
                    }
                    else
                    {
                        using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
                            response = await client.PostAsync(
                                $"{root}/zones/{zoneId}/dns_records", content, token).ConfigureAwait(false);
                    }

                    using (response)
                    {
                        string text = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
                        if (!response.IsSuccessStatusCode)
                            return new DdnsResult { Detail = $"写记录失败（HTTP {(int)response.StatusCode}）：{DescribeError(text)}" };

                        if (!ReadSuccess(text, out string apiError))
                            return new DdnsResult { Detail = "写记录被拒：" + apiError };

                        return new DdnsResult
                        {
                            Ok = true,
                            Changed = true,
                            Detail = (records.Count > 0 ? "已修改 " : "已新建 ") + config.RecordName + " → " + address
                        };
                    }
                }
            }

            /// <summary>把服务商的错误响应压成一句话：能解析出 errors[].message 就只用它，否则回退到原文截断。</summary>
            private static string DescribeError(string body)
            {
                if (!ReadSuccess(body, out string error) && !string.IsNullOrWhiteSpace(error))
                    return error.Trim();
                return Trim(body);
            }

            private static string ReadFirstId(string json, out string error)
            {
                error = "";
                try
                {
                    using (JsonDocument doc = JsonDocument.Parse(json))
                    {
                        JsonElement root = doc.RootElement;
                        if (!ReadSuccess(root, out error))
                            return null;
                        if (!root.TryGetProperty("result", out JsonElement result)
                            || result.ValueKind != JsonValueKind.Array || result.GetArrayLength() == 0)
                        {
                            error = "结果为空（zone 名是否正确？）";
                            return null;
                        }
                        return result[0].TryGetProperty("id", out JsonElement id) ? id.GetString() : null;
                    }
                }
                catch (Exception ex)
                {
                    error = "响应不是合法 JSON：" + ex.Message;
                    return null;
                }
            }

            private static List<(string id, string content)> ReadRecords(string json, out string error)
            {
                error = "";
                var list = new List<(string, string)>();
                try
                {
                    using (JsonDocument doc = JsonDocument.Parse(json))
                    {
                        JsonElement root = doc.RootElement;
                        if (!ReadSuccess(root, out error))
                            return null;
                        if (!root.TryGetProperty("result", out JsonElement result)
                            || result.ValueKind != JsonValueKind.Array)
                            return list;

                        foreach (JsonElement item in result.EnumerateArray())
                        {
                            string id = item.TryGetProperty("id", out JsonElement idElement) ? idElement.GetString() : "";
                            string content = item.TryGetProperty("content", out JsonElement contentElement)
                                ? contentElement.GetString()
                                : "";
                            if (!string.IsNullOrEmpty(id))
                                list.Add((id, content));
                        }
                    }
                    return list;
                }
                catch (Exception ex)
                {
                    error = "响应不是合法 JSON：" + ex.Message;
                    return null;
                }
            }

            private static bool ReadSuccess(string json, out string error)
            {
                error = "";
                try
                {
                    using (JsonDocument doc = JsonDocument.Parse(json))
                        return ReadSuccess(doc.RootElement, out error);
                }
                catch
                {
                    // 非 JSON 时交给调用方按 HTTP 状态判断
                    return true;
                }
            }

            private static bool ReadSuccess(JsonElement root, out string error)
            {
                error = "";
                if (root.TryGetProperty("success", out JsonElement success)
                    && success.ValueKind == JsonValueKind.False)
                {
                    if (root.TryGetProperty("errors", out JsonElement errors)
                        && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
                    {
                        JsonElement first = errors[0];
                        string message = first.TryGetProperty("message", out JsonElement msg) ? msg.GetString() : "";
                        string code = first.TryGetProperty("code", out JsonElement codeElement)
                            ? codeElement.GetRawText()
                            : "";
                        error = code + " " + message;
                    }
                    else
                    {
                        error = "服务商返回 success=false";
                    }
                    return false;
                }
                return true;
            }
        }

        #endregion

        #region DNSPod

        /// <summary>
        /// DNSPod（国内版）：表单提交，<c>login_token</c> 形如 <c>ID,Token</c>。
        /// 先 Record.List 找 AAAA，再 Record.Modify 或 Record.Create。
        /// </summary>
        private static class Dnspod
        {
            public static async Task<DdnsResult> PublishAsync(DdnsConfig config, string address, CancellationToken token)
            {
                string root = BaseOrDefault(config, "https://dnsapi.cn");
                string subDomain = StripZone(config.RecordName, config.ZoneName);

                using (HttpClient client = NewClient())
                {
                    Dictionary<string, string> listForm = BaseForm(config, "Record.List");
                    listForm["domain"] = config.ZoneName;
                    listForm["sub_domain"] = subDomain;
                    listForm["record_type"] = "AAAA";

                    string listText = await PostFormAsync(client, root + "/Record.List", listForm, token)
                        .ConfigureAwait(false);

                    if (!TryReadDnspod(listText, out int code, out string message))
                        return new DdnsResult { Detail = "Record.List 响应不可解析：" + Trim(listText) };
                    if (code != 1)
                    {
                        // 9110 / 报错文案含「记录列表为空」时表示还没有这条记录
                        if (!message.Contains("空"))
                            return new DdnsResult { Detail = $"Record.List 失败（code={code}）：{message}" };
                    }

                    string recordId = ReadFirstDnspodRecordId(listText, out string currentValue);
                    if (!string.IsNullOrEmpty(recordId)
                        && string.Equals(currentValue, address, StringComparison.OrdinalIgnoreCase))
                        return new DdnsResult { Ok = true, Changed = false, Detail = $"记录已是 {address}" };

                    Dictionary<string, string> writeForm = BaseForm(
                        config, string.IsNullOrEmpty(recordId) ? "Record.Create" : "Record.Modify");
                    writeForm["domain"] = config.ZoneName;
                    writeForm["sub_domain"] = subDomain;
                    writeForm["record_type"] = "AAAA";
                    writeForm["record_line"] = "默认";
                    writeForm["value"] = address;
                    if (config.Ttl > 0)
                        writeForm["ttl"] = config.Ttl.ToString(CultureInfo.InvariantCulture);
                    if (!string.IsNullOrEmpty(recordId))
                        writeForm["record_id"] = recordId;

                    string writeText = await PostFormAsync(client, root + "/" + writeForm["_action"], writeForm, token)
                        .ConfigureAwait(false);

                    if (!TryReadDnspod(writeText, out int writeCode, out string writeMessage))
                        return new DdnsResult { Detail = "写记录响应不可解析：" + Trim(writeText) };
                    if (writeCode != 1)
                        return new DdnsResult { Detail = $"写记录失败（code={writeCode}）：{writeMessage}" };

                    return new DdnsResult
                    {
                        Ok = true,
                        Changed = true,
                        Detail = (string.IsNullOrEmpty(recordId) ? "已新建 " : "已修改 ") + config.RecordName + " → " + address
                    };
                }
            }

            private static Dictionary<string, string> BaseForm(DdnsConfig config, string action)
            {
                // 注意：这里把 action 同时塞进表单再取用，避免为了传一个动作名再加一个参数
                return new Dictionary<string, string>
                {
                    ["login_token"] = config.Token,
                    ["format"] = "json",
                    ["lang"] = "cn",
                    ["error_on_empty"] = "no",
                    ["_action"] = action
                };
            }

            private static async Task<string> PostFormAsync(HttpClient client, string url,
                Dictionary<string, string> form, CancellationToken token)
            {
                // _action 只是本地标记，不能发给服务端
                var payload = form.Where(kv => kv.Key != "_action")
                    .Select(kv => new KeyValuePair<string, string>(kv.Key, kv.Value));
                using (var content = new FormUrlEncodedContent(payload))
                using (HttpResponseMessage response = await client.PostAsync(url, content, token).ConfigureAwait(false))
                    return await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            }

            private static bool TryReadDnspod(string json, out int code, out string message)
            {
                code = -1;
                message = "";
                try
                {
                    using (JsonDocument doc = JsonDocument.Parse(json))
                    {
                        if (!doc.RootElement.TryGetProperty("status", out JsonElement status))
                        {
                            message = "缺少 status 字段";
                            return false;
                        }
                        if (status.TryGetProperty("code", out JsonElement codeElement))
                        {
                            string raw = codeElement.ValueKind == JsonValueKind.String
                                ? codeElement.GetString()
                                : codeElement.GetRawText();
                            int.TryParse(raw, out code);
                        }
                        if (status.TryGetProperty("message", out JsonElement messageElement))
                            message = messageElement.GetString() ?? "";
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    message = ex.Message;
                    return false;
                }
            }

            private static string ReadFirstDnspodRecordId(string json, out string value)
            {
                value = "";
                try
                {
                    using (JsonDocument doc = JsonDocument.Parse(json))
                    {
                        if (!doc.RootElement.TryGetProperty("records", out JsonElement records)
                            || records.ValueKind != JsonValueKind.Array || records.GetArrayLength() == 0)
                            return "";

                        JsonElement first = records[0];
                        value = first.TryGetProperty("value", out JsonElement valueElement) ? valueElement.GetString() : "";
                        return first.TryGetProperty("id", out JsonElement idElement) ? idElement.GetString() : "";
                    }
                }
                catch
                {
                    return "";
                }
            }

            private static string StripZone(string recordName, string zoneName)
            {
                if (string.IsNullOrEmpty(zoneName))
                    return recordName;
                if (recordName.EndsWith("." + zoneName, StringComparison.OrdinalIgnoreCase))
                    return recordName.Substring(0, recordName.Length - zoneName.Length - 1);
                if (string.Equals(recordName, zoneName, StringComparison.OrdinalIgnoreCase))
                    return "@";
                return recordName;
            }
        }

        #endregion

        #region 阿里云

        /// <summary>
        /// 阿里云 DNS（RPC 风格）：GET + HMAC-SHA1 签名，先 DescribeSubDomainRecords 再
        /// UpdateDomainRecord 或 AddDomainRecord。
        /// 签名规则见官方文档「RPC 签名机制」，这里实现了 v1.0 的完整流程。
        /// </summary>
        private static class Aliyun
        {
            public static async Task<DdnsResult> PublishAsync(DdnsConfig config, string address, CancellationToken token)
            {
                string root = BaseOrDefault(config, "https://alidns.aliyuncs.com");

                using (HttpClient client = NewClient())
                {
                    var describe = new Dictionary<string, string>
                    {
                        ["Action"] = "DescribeSubDomainRecords",
                        ["SubDomain"] = config.RecordName,
                        ["Type"] = "AAAA"
                    };

                    string describeUrl = BuildSignedUrl(config, root, describe);
                    var (describeStatus, describeText) = await HttpGetAsync(client, describeUrl, token).ConfigureAwait(false);
                    if (describeStatus < 200 || describeStatus >= 300)
                        return new DdnsResult { Detail = $"DescribeSubDomainRecords 失败（HTTP {describeStatus}）：{Trim(describeText)}" };

                    if (!TryReadAliyun(describeText, out string aliyunError))
                        return new DdnsResult { Detail = "DescribeSubDomainRecords 失败：" + aliyunError };

                    string recordId = ReadFirstAliyunRecord(describeText, out string currentValue, out int total);

                    if (!string.IsNullOrEmpty(recordId)
                        && string.Equals(currentValue, address, StringComparison.OrdinalIgnoreCase))
                        return new DdnsResult { Ok = true, Changed = false, Detail = $"记录已是 {address}" };

                    Dictionary<string, string> write;
                    if (total > 1 && string.IsNullOrEmpty(recordId))
                        return new DdnsResult { Detail = "同名 AAAA 记录多于一条，无法安全判定要改哪条，请先手工整理" };

                    if (!string.IsNullOrEmpty(recordId))
                    {
                        write = new Dictionary<string, string>
                        {
                            ["Action"] = "UpdateDomainRecord",
                            ["RecordId"] = recordId,
                            ["RR"] = StripZone(config.RecordName, config.ZoneName),
                            ["Type"] = "AAAA",
                            ["Value"] = address
                        };
                    }
                    else
                    {
                        write = new Dictionary<string, string>
                        {
                            ["Action"] = "AddDomainRecord",
                            ["DomainName"] = config.ZoneName,
                            ["RR"] = StripZone(config.RecordName, config.ZoneName),
                            ["Type"] = "AAAA",
                            ["Value"] = address
                        };
                    }

                    if (config.Ttl > 0)
                        write["TTL"] = config.Ttl.ToString(CultureInfo.InvariantCulture);

                    string writeUrl = BuildSignedUrl(config, root, write);
                    var (writeStatus, writeText) = await HttpGetAsync(client, writeUrl, token).ConfigureAwait(false);
                    if (writeStatus < 200 || writeStatus >= 300)
                        return new DdnsResult { Detail = $"写记录失败（HTTP {writeStatus}）：{Trim(writeText)}" };

                    if (!TryReadAliyun(writeText, out string writeError))
                        return new DdnsResult { Detail = "写记录失败：" + writeError };

                    return new DdnsResult
                    {
                        Ok = true,
                        Changed = true,
                        Detail = (string.IsNullOrEmpty(recordId) ? "已新建 " : "已修改 ") + config.RecordName + " → " + address
                    };
                }
            }

            /// <summary>按阿里云 RPC v1.0 规则拼签名后的完整 URL。</summary>
            public static string BuildSignedUrl(DdnsConfig config, string root, Dictionary<string, string> actionParams)
            {
                var parameters = new Dictionary<string, string>(actionParams)
                {
                    ["Format"] = "JSON",
                    ["Version"] = "2015-01-09",
                    ["AccessKeyId"] = config.AccessKeyId,
                    ["SignatureMethod"] = "HMAC-SHA1",
                    ["Timestamp"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                    ["SignatureVersion"] = "1.0",
                    ["SignatureNonce"] = Guid.NewGuid().ToString("N")
                };

                string canonical = string.Join("&", parameters
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => PercentEncode(kv.Key) + "=" + PercentEncode(kv.Value)));

                string stringToSign = "GET&" + PercentEncode("/") + "&" + PercentEncode(canonical);
                string signature;
                using (var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(config.AccessKeySecret + "&")))
                {
                    signature = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(stringToSign)));
                }

                return root + "/?Signature=" + PercentEncode(signature) + "&" + canonical;
            }

            /// <summary>RFC 3986 编码：只保留 unreserved 字符，空格编成 %20 而不是 +。</summary>
            private static string PercentEncode(string value)
            {
                if (value == null)
                    return "";
                byte[] bytes = Encoding.UTF8.GetBytes(value);
                var sb = new StringBuilder(bytes.Length * 3);
                foreach (byte b in bytes)
                {
                    char c = (char)b;
                    if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9')
                        || c == '-' || c == '_' || c == '.' || c == '~')
                        sb.Append(c);
                    else
                        sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
                }
                return sb.ToString();
            }

            private static string ReadFirstAliyunRecord(string json, out string value, out int total)
            {
                value = "";
                total = 0;
                try
                {
                    using (JsonDocument doc = JsonDocument.Parse(json))
                    {
                        JsonElement root = doc.RootElement;
                        if (root.TryGetProperty("TotalCount", out JsonElement totalElement)
                            && totalElement.TryGetInt32(out int parsed))
                            total = parsed;

                        if (!root.TryGetProperty("DomainRecords", out JsonElement records)
                            || !records.TryGetProperty("Record", out JsonElement array)
                            || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() == 0)
                            return "";

                        JsonElement first = array[0];
                        value = first.TryGetProperty("Value", out JsonElement valueElement) ? valueElement.GetString() : "";
                        return first.TryGetProperty("RecordId", out JsonElement idElement) ? idElement.GetString() : "";
                    }
                }
                catch
                {
                    return "";
                }
            }

            private static bool TryReadAliyun(string json, out string error)
            {
                error = "";
                try
                {
                    using (JsonDocument doc = JsonDocument.Parse(json))
                    {
                        JsonElement root = doc.RootElement;
                        if (root.TryGetProperty("Code", out JsonElement code))
                        {
                            error = code.GetString()
                                    + (root.TryGetProperty("Message", out JsonElement message)
                                        ? " " + message.GetString()
                                        : "");
                            return false;
                        }
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    error = "响应不是合法 JSON：" + ex.Message;
                    return false;
                }
            }

            private static string StripZone(string recordName, string zoneName)
            {
                if (string.IsNullOrEmpty(zoneName))
                    return recordName;
                if (recordName.EndsWith("." + zoneName, StringComparison.OrdinalIgnoreCase))
                    return recordName.Substring(0, recordName.Length - zoneName.Length - 1);
                if (string.Equals(recordName, zoneName, StringComparison.OrdinalIgnoreCase))
                    return "@";
                return recordName;
            }
        }

        #endregion
    }
}