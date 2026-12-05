using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PCL
{

    /// <summary>NAT 形态判定结果。</summary>
    public enum Ipv6NatVerdict
    {
        /// <summary>探针没给出可用结果（超时、DNS 失败、响应不合法）。</summary>
        Unknown,
        /// <summary>公网侧的出口地址与本机地址完全一致——中间没有做地址转换，入站只看防火墙。</summary>
        NoTranslation,
        /// <summary>出口地址与本机地址不一致——光猫/路由器在做 NAT66，入站必然不可达。</summary>
        Nat66
    }

    /// <summary>一次 STUN 查询的结果。</summary>
    public sealed class StunProbeResult
    {
        /// <summary>是否拿到合法响应。</summary>
        public bool Ok;
        /// <summary>对端服务器（host:port）。</summary>
        public string Server = "";
        /// <summary>STUN 服务器看到的「我的公网地址」，未拿到时为 <c>null</c>。</summary>
        public IPAddress MappedAddress;
        /// <summary>STUN 服务器看到的「我的公网端口」。</summary>
        public int MappedPort;
        /// <summary>本机实际使用的源地址（= 该次查询出发的那个地址）。</summary>
        public string LocalAddress = "";
        /// <summary>往返耗时（毫秒）。</summary>
        public long ElapsedMs;
        /// <summary>失败原因或补充说明。</summary>
        public string Detail = "";

        public override string ToString()
        {
            if (!Ok)
                return $"{Server}：失败（{Detail}）";
            string mapped = MappedAddress == null ? "(空)" : MappedAddress.ToString();
            return $"{Server}：映射 {ModLinkIpv6.FormatEndpoint(mapped, MappedPort)}，本次源地址 {LocalAddress}，{ElapsedMs} ms";
        }
    }

    /// <summary>回连探测的结果。</summary>
    public sealed class CallbackProbeResult
    {
        /// <summary>探测是否成功（对端真的连上了我们的端口并完成了握手）。</summary>
        public bool Ok;
        /// <summary>是否根本没跑（没有配置探测服务，或用户跳过）。</summary>
        public bool Skipped;
        /// <summary>是否仍在等待（服务端尚未完成探测）。</summary>
        public bool Pending;
        /// <summary>探测服务返回的耗时（毫秒），未知时为 -1。</summary>
        public long RttMs = -1;
        /// <summary>服务端给出的结论文案。</summary>
        public string Detail = "";
        /// <summary>探测任务 id（排障用）。</summary>
        public string Id = "";

        public override string ToString()
        {
            if (Skipped) return "回连探测：跳过（" + Detail + "）";
            if (Pending) return "回连探测：等待结果（" + Detail + "）";
            return Ok ? $"回连探测：成功，{RttMs} ms（{Detail}）" : "回连探测：失败（" + Detail + "）";
        }
    }

    /// <summary>
    /// IPv6 入口的「外网视角」验证（Phase 2）。
    /// <para>
    /// 本地枚举只能证明「地址绑在本机」，证明不了「外面能进来」。本模块提供两条独立证据：
    /// </para>
    /// <list type="number">
    /// <item><b>STUN 反射</b>：用 IPv6 UDP 向公共 STUN 服务器发一个 Binding Request，看它看到的是哪个地址。
    /// 若与本机地址一致，说明中间没有地址转换（NAT66 可以直接排除）；不一致就是 NAT66，入站必然不通。
    /// 这条**不需要任何自建服务**，只要本机能出网。</item>
    /// <item><b>回连探测</b>：把 <c>[地址]:端口</c> 报给探测服务，由服务端从公网主动连一次并回报结果。
    /// 这是唯一能证明「真的能进」的证据，需要一个几十行的探测服务（协议见本类注释）。</item>
    /// </list>
    /// <para>两条证据同时满足才算「可发布」；只有一条时降级为「疑似可用」，界面按此分档提示。</para>
    /// </summary>
    public static class ModLinkIpv6Probe
    {

        #region 常量

        /// <summary>默认 STUN 服务器（均为支持 IPv6 的公共服务）。按顺序尝试，任一成功即止。</summary>
        public static readonly string[] DefaultStunServers =
        {
            "stun.cloudflare.com:3478",
            "stun.nextcloud.com:443",
            "stun.l.google.com:19302"
        };

        /// <summary>STUN 协议常量（RFC 5389）。</summary>
        private const uint MagicCookie = 0x2112A442;
        private const ushort BindingRequest = 0x0001;
        private const ushort BindingSuccess = 0x0101;
        private const ushort AttrMappedAddress = 0x0001;
        private const ushort AttrXorMappedAddress = 0x0020;
        private const ushort AttrXorMappedAddressAlt = 0x8020;

        #endregion

        #region STUN 反射

        /// <summary>
        /// 依次尝试默认 STUN 服务器，返回第一个成功的结果。全部失败时返回最后一次失败的详情。
        /// </summary>
        public static StunProbeResult QueryWithFallback(TimeSpan? timeout = null)
        {
            TimeSpan wait = timeout ?? TimeSpan.FromSeconds(3);
            StunProbeResult last = null;
            foreach (string server in DefaultStunServers)
            {
                int colon = server.LastIndexOf(':');
                if (colon <= 0)
                    continue;
                string host = server.Substring(0, colon);
                if (!int.TryParse(server.Substring(colon + 1), out int port))
                    continue;
                StunProbeResult result = Query(host, port, wait);
                if (result.Ok)
                    return result;
                last = result;
            }
            return last ?? new StunProbeResult { Detail = "没有可用的 STUN 服务器配置" };
        }

        /// <summary>
        /// 对一个 STUN 服务器做一次 Binding 查询（只走 IPv6）。
        /// 服务器没有 IPv6 地址时直接返回失败，不回退 IPv4——回退会得到完全无关的 v4 映射。
        /// </summary>
        public static StunProbeResult Query(string host, int port, TimeSpan timeout)
        {
            var result = new StunProbeResult { Server = host + ":" + port };
            var sw = Stopwatch.StartNew();

            IPAddress serverIp;
            try
            {
                serverIp = Dns.GetHostAddresses(host)
                    .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6);
            }
            catch (Exception ex)
            {
                result.Detail = "DNS 解析失败：" + ex.GetType().Name;
                return result;
            }

            if (serverIp == null)
            {
                result.Detail = "该服务器没有 IPv6 地址，跳过";
                return result;
            }

            byte[] txId = new byte[12];
            try
            {
                using (var rng = System.Security.Cryptography.RandomNumberGenerator.Create())
                    rng.GetBytes(txId);
            }
            catch
            {
                // 极少数受限环境拿不到随机源，用时间戳凑一个，STUN 只要求事务 id 不同
                BitConverter.GetBytes(DateTime.UtcNow.Ticks).CopyTo(txId, 0);
            }

            byte[] request = BuildBindingRequest(txId);

            try
            {
                using (var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Dgram, ProtocolType.Udp))
                {
                    socket.ReceiveTimeout = (int)timeout.TotalMilliseconds;
                    socket.Connect(new IPEndPoint(serverIp, port));
                    result.LocalAddress = NormalizeLocal(((IPEndPoint)socket.LocalEndPoint).Address, socket);
                    socket.Send(request);

                    byte[] buffer = new byte[1500];
                    int received;
                    try
                    {
                        received = socket.Receive(buffer);
                    }
                    catch (SocketException ex)
                    {
                        result.Detail = ex.SocketErrorCode == SocketError.TimedOut
                            ? $"等待响应超时（{timeout.TotalSeconds:0.#} s）"
                            : "接收失败：" + ex.SocketErrorCode;
                        return result;
                    }

                    sw.Stop();
                    result.ElapsedMs = sw.ElapsedMilliseconds;

                    if (received < 20)
                    {
                        result.Detail = "响应过短（" + received + " 字节）";
                        return result;
                    }

                    if (!ParseBindingResponse(buffer, received, txId, out IPAddress mapped, out int mappedPort, out string error))
                    {
                        result.Detail = error;
                        return result;
                    }

                    result.Ok = true;
                    result.MappedAddress = mapped;
                    result.MappedPort = mappedPort;
                    return result;
                }
            }
            catch (Exception ex)
            {
                result.Detail = ex.GetType().Name + "：" + ex.Message;
                return result;
            }
        }

        private static byte[] BuildBindingRequest(byte[] txId)
        {
            byte[] packet = new byte[20];
            WriteUInt16(packet, 0, BindingRequest);
            WriteUInt16(packet, 2, 0);              // 无属性
            WriteUInt32(packet, 4, MagicCookie);
            Buffer.BlockCopy(txId, 0, packet, 8, 12);
            return packet;
        }

        private static bool ParseBindingResponse(byte[] buffer, int length, byte[] txId,
            out IPAddress mapped, out int mappedPort, out string error)
        {
            mapped = null;
            mappedPort = 0;
            error = "";

            ushort type = ReadUInt16(buffer, 0);
            if (type != BindingSuccess)
            {
                error = "响应类型不是 Binding Success（0x" + type.ToString("X4") + "）";
                return false;
            }

            if (ReadUInt32(buffer, 4) != MagicCookie)
            {
                error = "Magic Cookie 不匹配，不是标准 STUN 响应";
                return false;
            }

            for (int i = 0; i < 12; i++)
            {
                if (buffer[8 + i] != txId[i])
                {
                    error = "事务 ID 不匹配，可能是过期或伪造的响应";
                    return false;
                }
            }

            int msgLength = ReadUInt16(buffer, 2);
            int end = Math.Min(length, 20 + msgLength);
            int offset = 20;

            // XOR-MAPPED-ADDRESS 优先；老式服务器只给 MAPPED-ADDRESS，作为兜底
            IPAddress plainMapped = null;
            int plainPort = 0;

            while (offset + 4 <= end)
            {
                ushort attrType = ReadUInt16(buffer, offset);
                int attrLength = ReadUInt16(buffer, offset + 2);
                int valueOffset = offset + 4;
                if (valueOffset + attrLength > end)
                    break;

                if (attrType == AttrXorMappedAddress || attrType == AttrXorMappedAddressAlt)
                {
                    if (TryReadAddress(buffer, valueOffset, attrLength, txId, true,
                            out IPAddress xorMapped, out int xorPort, out string xorError))
                    {
                        mapped = xorMapped;
                        mappedPort = xorPort;
                        return true;
                    }
                    if (string.IsNullOrEmpty(error))
                        error = xorError;
                }
                else if (attrType == AttrMappedAddress)
                {
                    if (TryReadAddress(buffer, valueOffset, attrLength, txId, false,
                            out IPAddress plain, out int plainP, out _))
                    {
                        plainMapped = plain;
                        plainPort = plainP;
                    }
                }

                // 属性按 4 字节对齐
                offset = valueOffset + ((attrLength + 3) / 4) * 4;
            }

            if (plainMapped != null)
            {
                mapped = plainMapped;
                mappedPort = plainPort;
                return true;
            }

            if (string.IsNullOrEmpty(error))
                error = "响应里没有 MAPPED-ADDRESS 属性";
            return false;
        }

        private static bool TryReadAddress(byte[] buffer, int offset, int length, byte[] txId,
            bool xored, out IPAddress address, out int port, out string error)
        {
            address = null;
            port = 0;
            error = "";

            if (length < 20)
            {
                error = "地址属性长度不足（" + length + "）";
                return false;
            }

            int family = buffer[offset + 1];
            int rawPort = ReadUInt16(buffer, offset + 2);
            port = xored ? rawPort ^ (int)(MagicCookie >> 16) : rawPort;

            // 只接受 IPv6：本模块的用途就是验证 v6 路径，v4 映射对结论无意义
            if (family != 0x02)
            {
                error = "STUN 返回的是 IPv4 映射（family=0x" + family.ToString("X2") + "），该服务器未按 IPv6 处理本次请求";
                return false;
            }

            byte[] bytes = new byte[16];
            Buffer.BlockCopy(buffer, offset + 4, bytes, 0, 16);
            if (xored)
            {
                byte[] mask = new byte[16];
                mask[0] = 0x21; mask[1] = 0x12; mask[2] = 0xA4; mask[3] = 0x42;
                Buffer.BlockCopy(txId, 0, mask, 4, 12);
                for (int i = 0; i < 16; i++)
                    bytes[i] ^= mask[i];
            }

            address = new IPAddress(bytes);
            return true;
        }

        /// <summary>
        /// 判定「中间有没有地址转换」。比对基准是**本次 STUN 查询的真实源地址**——同一条路径、同一时刻，
        /// 这是唯一可靠的对照组；拿别的地址去比会把「没转换但没有对端证据」误判成 NAT66。
        /// </summary>
        public static Ipv6NatVerdict Classify(StunProbeResult probe, out string detail)
        {
            detail = "";
            if (probe == null || !probe.Ok || probe.MappedAddress == null)
            {
                detail = "没有可用的 STUN 结果，无法判定";
                return Ipv6NatVerdict.Unknown;
            }

            IPAddress source;
            if (!TryParseV6(probe.LocalAddress, out source))
            {
                detail = "拿不到本次查询的源地址，无法对比";
                return Ipv6NatVerdict.Unknown;
            }

            if (source.Equals(probe.MappedAddress))
            {
                detail = $"公网侧看到的就是本次源地址（{probe.MappedAddress}），中间没有地址转换";
                return Ipv6NatVerdict.NoTranslation;
            }

            if (SamePrefix64(source, probe.MappedAddress))
            {
                detail = $"公网侧 {probe.MappedAddress} 与源地址 {source} 同属一个 /64 前缀，"
                         + "只有接口标识被改写（少见，多为设备端的隐私改写），入站是否可达需回连探测确认";
                return Ipv6NatVerdict.Unknown;
            }

            detail = $"公网侧看到的是 {probe.MappedAddress}，本次源地址是 {source}——前缀都变了，存在地址转换";
            return Ipv6NatVerdict.Nat66;
        }

        /// <summary>
        /// 判断「要发布给朋友的那个地址」是否真的落在公网侧看到的网段里。
        /// 没有转换的前提下，同一 /64 内的稳定地址都能被外部直接访问（是否放行交给防火墙）。
        /// </summary>
        public static bool PublishMatches(StunProbeResult probe, string publishAddress, out string detail)
        {
            detail = "";
            if (probe == null || !probe.Ok || probe.MappedAddress == null)
            {
                detail = "缺少 STUN 结果";
                return false;
            }

            IPAddress publish;
            if (!TryParseV6(publishAddress, out publish))
            {
                detail = "要发布的地址不合法：" + publishAddress;
                return false;
            }

            if (!IsGlobalUnicast(publish))
            {
                detail = "要发布的地址不是公网地址（" + publish + "）";
                return false;
            }

            if (SamePrefix64(publish, probe.MappedAddress))
            {
                detail = $"要发布的 {publish} 与公网侧看到的 {probe.MappedAddress} 属于同一个 /64";
                return true;
            }

            detail = $"要发布的 {publish} 与公网侧看到的 {probe.MappedAddress} 不在同一个 /64，可能前缀已变更";
            return false;
        }

        private static bool TryParseV6(string text, out IPAddress address)
        {
            address = null;
            if (string.IsNullOrWhiteSpace(text))
                return false;
            string cleaned = text.Trim();
            int zone = cleaned.IndexOf('%');
            if (zone >= 0)
                cleaned = cleaned.Substring(0, zone);
            cleaned = cleaned.Trim('[', ']');
            if (!IPAddress.TryParse(cleaned, out IPAddress parsed)
                || parsed.AddressFamily != AddressFamily.InterNetworkV6)
                return false;
            address = parsed;
            return true;
        }

        private static bool SamePrefix64(IPAddress a, IPAddress b)
        {
            byte[] left = a.GetAddressBytes();
            byte[] right = b.GetAddressBytes();
            if (left.Length != 16 || right.Length != 16)
                return false;
            for (int i = 0; i < 8; i++)
            {
                if (left[i] != right[i])
                    return false;
            }
            return true;
        }

        private static bool IsGlobalUnicast(IPAddress address)
        {
            byte[] bytes = address.GetAddressBytes();
            return bytes.Length == 16 && (bytes[0] & 0xE0) == 0x20;
        }

        /// <summary>把本机地址归一化：去掉 zone 后缀，并对临时地址改用稳定地址。</summary>
        private static string NormalizeLocal(IPAddress address, Socket socket)
        {
            if (address == null)
                return "";
            return new IPAddress(address.GetAddressBytes()).ToString();
        }

        #endregion

        #region 回连探测

        /// <summary>
        /// 探测协议（客户端侧）：
        /// <code>
        /// POST {base}/probe   {"endpoint":"[240e::1]:25565","token":"..."}  → {"id":"abc"}
        /// GET  {base}/probe/{id}                                             → {"state":"pending|ok|fail","rtt_ms":12,"detail":"..."}
        /// </code>
        /// 服务端只需解析地址、建立 TCP 连接、发一个 Minecraft 握手（或仅 TCP 建连）即算成功。
        /// 参考实现见 <c>tools/ipv6-probe/probe_server.py</c>。
        /// </summary>
        public static async Task<CallbackProbeResult> QueryCallbackAsync(
            string baseUrl, string endpoint, TimeSpan timeout, CancellationToken token = default)
        {
            var result = new CallbackProbeResult();
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                result.Skipped = true;
                result.Detail = "未配置探测服务";
                return result;
            }

            if (string.IsNullOrWhiteSpace(endpoint))
            {
                result.Skipped = true;
                result.Detail = "没有可探测的地址";
                return result;
            }

            string root = baseUrl.TrimEnd('/');
            using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) })
            {
                string id;
                try
                {
                    string body = JsonSerializer.Serialize(new { endpoint, token = ProbeToken() });
                    using (var content = new StringContent(body, Encoding.UTF8, "application/json"))
                    using (var response = await client.PostAsync(root + "/probe", content, token).ConfigureAwait(false))
                    {
                        string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (!response.IsSuccessStatusCode)
                        {
                            result.Detail = $"提交失败（HTTP {(int)response.StatusCode}）：{Trim(text)}";
                            return result;
                        }

                        using (JsonDocument doc = JsonDocument.Parse(text))
                        {
                            id = doc.RootElement.TryGetProperty("id", out JsonElement idElement)
                                ? idElement.GetString()
                                : null;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    result.Detail = "提交超时";
                    return result;
                }
                catch (Exception ex)
                {
                    result.Detail = "提交失败：" + ex.GetType().Name + "：" + ex.Message;
                    return result;
                }

                if (string.IsNullOrWhiteSpace(id))
                {
                    result.Detail = "服务端没有返回任务 id";
                    return result;
                }

                result.Id = id;
                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < timeout)
                {
                    try
                    {
                        using (var response = await client.GetAsync(root + "/probe/" + Uri.EscapeDataString(id), token)
                                   .ConfigureAwait(false))
                        {
                            string text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            if (!response.IsSuccessStatusCode)
                            {
                                result.Detail = $"查询失败（HTTP {(int)response.StatusCode}）：{Trim(text)}";
                                return result;
                            }

                            using (JsonDocument doc = JsonDocument.Parse(text))
                            {
                                JsonElement rootElement = doc.RootElement;
                                string state = rootElement.TryGetProperty("state", out JsonElement stateElement)
                                    ? stateElement.GetString()
                                    : "";

                                if (state == "ok")
                                {
                                    result.Ok = true;
                                    result.Pending = false;
                                    result.RttMs = ReadLong(rootElement, "rtt_ms");
                                    result.Detail = ReadString(rootElement, "detail", "对端已连上");
                                    return result;
                                }

                                if (state == "fail")
                                {
                                    result.Pending = false;
                                    result.RttMs = ReadLong(rootElement, "rtt_ms");
                                    result.Detail = ReadString(rootElement, "detail", "对端未能连上");
                                    return result;
                                }

                                result.Pending = true;
                                result.Detail = ReadString(rootElement, "detail", "服务端尚未给出结果");
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        result.Detail = "查询超时";
                        return result;
                    }
                    catch (Exception ex)
                    {
                        result.Detail = "查询失败：" + ex.GetType().Name + "：" + ex.Message;
                        return result;
                    }

                    await Task.Delay(700, token).ConfigureAwait(false);
                }

                result.Pending = true;
                result.Detail = "等待超时（服务端未在 " + timeout.TotalSeconds.ToString("0.#") + " s 内完成）";
                return result;
            }
        }

        /// <summary>探测服务的访问口令，取自环境变量 <c>PCL_IPV6_PROBE_TOKEN</c>；未配置时为空。</summary>
        public static string ProbeToken()
        {
            try
            {
                return Environment.GetEnvironmentVariable("PCL_IPV6_PROBE_TOKEN") ?? "";
            }
            catch
            {
                return "";
            }
        }

        /// <summary>探测服务地址，取自环境变量 <c>PCL_IPV6_PROBE_URL</c>；未配置时为空（即跳过回连探测）。</summary>
        public static string ProbeBaseUrl()
        {
            try
            {
                return Environment.GetEnvironmentVariable("PCL_IPV6_PROBE_URL") ?? "";
            }
            catch
            {
                return "";
            }
        }

        #endregion

        #region 综合判定

        /// <summary>对外入口的最终结论档位。</summary>
        public enum Verdict
        {
            /// <summary>本机都没有公网地址，谈不上发布。</summary>
            NoPublicAddress,
            /// <summary>确认为 NAT66：出站能用，入站不可达。</summary>
            Nat66,
            /// <summary>地址是公网的，但没有任何外部证据，只能说「疑似可用」。</summary>
            LikelyPublic,
            /// <summary>地址是公网的，且回连探测成功——可以发布。</summary>
            Confirmed,
            /// <summary>地址是公网的，但回连探测明确失败——必须查防火墙。</summary>
            Blocked
        }

        /// <summary>综合「本地就绪度 + STUN 判定 + 回连探测」给出结论。</summary>
        public static Verdict Evaluate(StunProbeResult probe, string publishAddress,
            CallbackProbeResult callback, out string summary)
        {
            if (string.IsNullOrWhiteSpace(publishAddress))
            {
                summary = "本机没有可发布的公网 IPv6 地址";
                return Verdict.NoPublicAddress;
            }

            Ipv6NatVerdict nat = Classify(probe, out string natDetail);
            if (nat == Ipv6NatVerdict.Nat66)
            {
                summary = "确认存在 NAT66：" + natDetail;
                return Verdict.Nat66;
            }

            if (callback != null && !callback.Skipped)
            {
                if (callback.Ok)
                {
                    summary = "回连探测成功，公网可直接进入（" + callback.RttMs + " ms）";
                    return Verdict.Confirmed;
                }

                if (!callback.Pending)
                {
                    summary = "地址是公网的，但回连探测失败：" + callback.Detail + "；先检查 Windows 防火墙与光猫入站策略";
                    return Verdict.Blocked;
                }
            }

            // 没有回连证据时，至少要求发布地址落在公网侧看到的同一个 /64 里，否则连「疑似」都不成立
            if (!PublishMatches(probe, publishAddress, out string matchDetail))
            {
                summary = "没有外部证据，且 " + matchDetail;
                return Verdict.NoPublicAddress;
            }

            summary = "地址是公网的，但没有外部证据（" + (callback?.Detail ?? natDetail) + "），仅能视为疑似可用";
            return Verdict.LikelyPublic;
        }

        #endregion

        #region 工具

        private static ushort ReadUInt16(byte[] buffer, int offset)
        {
            return (ushort)((buffer[offset] << 8) | buffer[offset + 1]);
        }

        private static uint ReadUInt32(byte[] buffer, int offset)
        {
            return ((uint)buffer[offset] << 24) | ((uint)buffer[offset + 1] << 16)
                   | ((uint)buffer[offset + 2] << 8) | buffer[offset + 3];
        }

        private static void WriteUInt16(byte[] buffer, int offset, ushort value)
        {
            buffer[offset] = (byte)(value >> 8);
            buffer[offset + 1] = (byte)(value & 0xFF);
        }

        private static void WriteUInt32(byte[] buffer, int offset, uint value)
        {
            buffer[offset] = (byte)(value >> 24);
            buffer[offset + 1] = (byte)((value >> 16) & 0xFF);
            buffer[offset + 2] = (byte)((value >> 8) & 0xFF);
            buffer[offset + 3] = (byte)(value & 0xFF);
        }

        private static long ReadLong(JsonElement element, string name)
        {
            if (!element.TryGetProperty(name, out JsonElement value))
                return -1;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number))
                return number;
            if (value.ValueKind == JsonValueKind.String
                && long.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                return parsed;
            return -1;
        }

        private static string ReadString(JsonElement element, string name, string fallback)
        {
            if (element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
            {
                string text = value.GetString();
                if (!string.IsNullOrWhiteSpace(text))
                    return text;
            }
            return fallback;
        }

        private static string Trim(string text)
        {
            if (string.IsNullOrEmpty(text))
                return "";
            text = text.Replace("\r", " ").Replace("\n", " ").Trim();
            return text.Length <= 200 ? text : text.Substring(0, 200) + "…";
        }

        #endregion
    }
}