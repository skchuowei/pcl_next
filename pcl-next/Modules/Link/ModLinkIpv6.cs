using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using MeloongCore;

namespace PCL
{

    /// <summary>IPv6 入口就绪度。按「能不能直接发给朋友」从低到高排列。</summary>
    public enum Ipv6Readiness
    {
        /// <summary>系统里连一个非回环的 IPv6 单播地址都没有，多半是协议栈被关掉了。</summary>
        NoStack,
        /// <summary>只有链路本地地址（fe80::/10），出了本网段就不可达。</summary>
        OnlyLinkLocal,
        /// <summary>只有唯一本地地址（fc00::/7，类比 IPv4 的 192.168），不是公网地址。</summary>
        OnlyUniqueLocal,
        /// <summary>有全局地址，但全是临时地址（Windows 隐私扩展生成，几小时就换），不能拿去发布。</summary>
        OnlyTemporary,
        /// <summary>至少有一个稳定可用的全局地址，可以作为公网入口。</summary>
        Ready
    }

    /// <summary>单个 IPv6 地址的画像。</summary>
    public sealed class Ipv6AddressInfo
    {
        /// <summary>规范化后的地址文本（已去掉 %zone 后缀）。</summary>
        public string Address = "";
        /// <summary>所在网卡名称。</summary>
        public string InterfaceName = "";
        /// <summary>所在网卡描述。</summary>
        public string InterfaceDescription = "";
        /// <summary>网卡是否处于 Up 状态。</summary>
        public bool InterfaceUp;
        /// <summary>网卡类型（Ethernet / Wireless80211 / Tunnel / Loopback ...）。</summary>
        public string InterfaceType = "";
        /// <summary>是否疑似虚拟网卡（Hyper-V / TAP / VPN / 组网工具等）。</summary>
        public bool IsVirtual;
        /// <summary>是否全局地址（2000::/3）。</summary>
        public bool IsGlobal;
        /// <summary>是否唯一本地地址（fc00::/7）。</summary>
        public bool IsUniqueLocal;
        /// <summary>是否链路本地地址（fe80::/10）。</summary>
        public bool IsLinkLocal;
        /// <summary>是否临时地址（Windows 隐私扩展）。</summary>
        public bool IsTemporary;
        /// <summary>是否隧道/过渡技术地址（Teredo、6to4、ISATAP）。</summary>
        public bool IsTransition;
        /// <summary>前缀来源（RouterAdvertisement / Dhcp / Manual / WellKnown ...）。</summary>
        public string PrefixOrigin = "";
        /// <summary>前缀长度（家宽 SLAAC 通常是 64）。</summary>
        public int PrefixLength;
        /// <summary>该网卡是否配置了 IPv6 网关。</summary>
        public bool HasGateway;
        /// <summary>排序分，越高越适合当公网入口。</summary>
        public int Score;

        /// <summary>一行人读描述，供自检与日志使用。</summary>
        public override string ToString()
        {
            string kind = IsGlobal ? "全局" : IsUniqueLocal ? "ULA" : IsLinkLocal ? "链路本地" : "其他";
            var tags = new List<string>();
            if (IsTemporary) tags.Add("临时");
            if (IsTransition) tags.Add("过渡");
            if (IsVirtual) tags.Add("虚拟网卡");
            if (!InterfaceUp) tags.Add("未启用");
            if (!HasGateway) tags.Add("无网关");
            string suffix = tags.Count == 0 ? "" : "（" + string.Join("/", tags) + "）";
            return $"{Address}  [{kind}{suffix}]  {InterfaceName}  /{PrefixLength}  {PrefixOrigin}";
        }
    }

    /// <summary>
    /// 本机 IPv6 入口能力（纯本地实现，不联网）。
    /// <para>
    /// 职责只有四件事：枚举本机 IPv6 地址并分类、挑出最适合对外发布的那个、验证双栈绑定与地址自连、
    /// 生成可直接发给朋友的 <c>[地址]:端口</c> 分享串。所有判定都在进程内完成，不发任何网络请求，
    /// 因此可以在开服前无条件调用。
    /// </para>
    /// <para>
    /// 明确不做（留给后续阶段）：光猫/路由器放行、DDNS 更新、外网回连探测。这三件都需要外部条件，
    /// 放到 <c>计划-联机IPv6本地入口.md</c> 的 Phase 2/3。
    /// </para>
    /// </summary>
    public static class ModLinkIpv6
    {

        #region 常量

        /// <summary>虚拟网卡识别关键字（小写匹配网卡名与描述）。组网工具与虚拟机网卡都不该被当成公网入口。</summary>
        private static readonly string[] VirtualKeywords =
        {
            "vethernet", "hyper-v", "virtualbox", "vmware", "tap-", "tap0", "tun", "wintun",
            "wireguard", "zerotier", "easytier", "tailscale", "openvpn", "vpn", "loopback",
            "docker", "wsl", "bluetooth"
        };

        #endregion

        #region 枚举与分类

        /// <summary>
        /// 枚举本机全部 IPv6 单播地址（含链路本地与临时地址），每项带分类与评分。
        /// 单个网卡读失败只跳过该网卡，不影响整体结果。
        /// </summary>
        public static List<Ipv6AddressInfo> Snapshot()
        {
            var list = new List<Ipv6AddressInfo>();
            NetworkInterface[] nics;
            try
            {
                nics = NetworkInterface.GetAllNetworkInterfaces();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机 IPv6：枚举网卡失败");
                return list;
            }

            foreach (NetworkInterface nic in nics)
            {
                IPInterfaceProperties props;
                try
                {
                    props = nic.GetIPProperties();
                }
                catch
                {
                    continue;
                }

                bool hasGateway = false;
                try
                {
                    hasGateway = props.GatewayAddresses.Any(g =>
                        g.Address != null && g.Address.AddressFamily == AddressFamily.InterNetworkV6);
                }
                catch
                {
                    // 部分虚拟网卡在取网关时会抛，忽略即可
                }

                bool isVirtual = IsVirtualNic(nic);
                string typeName = nic.NetworkInterfaceType.ToString();

                foreach (UnicastIPAddressInformation info in props.UnicastAddresses)
                {
                    IPAddress ip = info.Address;
                    if (ip == null || ip.AddressFamily != AddressFamily.InterNetworkV6)
                        continue;
                    if (IPAddress.IPv6Loopback.Equals(ip))
                        continue;

                    var item = new Ipv6AddressInfo
                    {
                        Address = Normalize(ip),
                        InterfaceName = nic.Name,
                        InterfaceDescription = nic.Description,
                        InterfaceUp = nic.OperationalStatus == OperationalStatus.Up,
                        InterfaceType = typeName,
                        IsVirtual = isVirtual,
                        IsLinkLocal = ip.IsIPv6LinkLocal,
                        IsUniqueLocal = IsUniqueLocal(ip),
                        IsGlobal = IsGlobalUnicast(ip),
                        IsTransition = IsTransition(ip),
                        HasGateway = hasGateway,
                        PrefixLength = info.PrefixLength
                    };

                    try
                    {
                        item.IsTemporary = info.IsTransient;
                    }
                    catch
                    {
                        // 老系统或不支持的实现上没有这个属性，按非临时处理
                        item.IsTemporary = false;
                    }

                    // 兜底判据：Windows 的隐私扩展地址有时 IsTransient 取不到（尤其是 ULA），
                    // 这类地址的表现是「随机后缀 + /128」，按临时地址处理，避免被误发布。
                    try
                    {
                        if (!item.IsTemporary && info.PrefixLength == 128
                            && info.SuffixOrigin == SuffixOrigin.Random)
                            item.IsTemporary = true;
                    }
                    catch
                    {
                        // 同上，取不到就跳过
                    }

                    try
                    {
                        item.PrefixOrigin = info.PrefixOrigin.ToString();
                    }
                    catch
                    {
                        item.PrefixOrigin = "Unknown";
                    }

                    item.Score = Score(item);
                    list.Add(item);
                }
            }

            return list.OrderByDescending(x => x.Score).ThenBy(x => x.Address).ToList();
        }

        /// <summary>
        /// 挑出最适合对外发布的一个地址。没有可用地址时返回 <c>null</c>。
        /// 只考虑：全局单播、非临时、非过渡技术、网卡 Up、非虚拟网卡。
        /// </summary>
        public static Ipv6AddressInfo Pick()
        {
            return Snapshot().FirstOrDefault(x =>
                x.IsGlobal && !x.IsTemporary && !x.IsTransition && x.InterfaceUp && !x.IsVirtual);
        }

        /// <summary>当前就绪度。</summary>
        public static Ipv6Readiness Readiness
        {
            get
            {
                List<Ipv6AddressInfo> all = Snapshot();
                if (all.Count == 0)
                    return Ipv6Readiness.NoStack;
                if (all.Any(x => x.IsGlobal && !x.IsTemporary && x.InterfaceUp))
                    return Ipv6Readiness.Ready;
                if (all.Any(x => x.IsGlobal))
                    return Ipv6Readiness.OnlyTemporary;
                if (all.Any(x => x.IsUniqueLocal))
                    return Ipv6Readiness.OnlyUniqueLocal;
                return Ipv6Readiness.OnlyLinkLocal;
            }
        }

        #endregion

        #region 分享串与验证

        /// <summary>把地址与端口拼成可直接贴给朋友的连接串（<c>[地址]:端口</c>）。没有可用地址时返回空串。</summary>
        public static string ShareAddress(int port)
        {
            Ipv6AddressInfo best = Pick();
            return best == null ? "" : FormatEndpoint(best.Address, port);
        }

        /// <summary>IPv6 字面量必须加方括号，否则 MC 客户端会把冒号当成端口分隔符。</summary>
        public static string FormatEndpoint(string address, int port)
        {
            if (string.IsNullOrWhiteSpace(address))
                return "";
            string addr = address.Trim();
            int zone = addr.IndexOf('%');
            if (zone >= 0)
                addr = addr.Substring(0, zone);
            return port > 0 ? $"[{addr}]:{port}" : $"[{addr}]";
        }

        /// <summary>
        /// 验证双栈监听：在 <c>[::]</c> 上绑定一次，确认本机既能接 v4 也能接 v6。
        /// <paramref name="port"/> 传 0 时由系统分配，结果从 <paramref name="boundPort"/> 取回。
        /// </summary>
        public static bool TryDualStackBind(int port, out int boundPort, out string detail)
        {
            boundPort = 0;
            detail = "";
            try
            {
                using (var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp))
                {
                    socket.DualMode = true;
                    socket.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                    socket.Listen(1);
                    boundPort = ((IPEndPoint)socket.LocalEndPoint).Port;
                    detail = $"双栈绑定成功：监听 [::]:{boundPort}，DualMode={socket.DualMode}";
                    return true;
                }
            }
            catch (Exception ex)
            {
                detail = "双栈绑定失败：" + ex.GetType().Name + "：" + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 地址自连：在指定地址上起一个临时监听，再从本机连回去，收发一个字节。
        /// 能通过说明「这个地址确实绑在本机、协议栈可用」；不代表外网可达。
        /// </summary>
        public static bool TrySelfConnect(string address, int port, out string detail)
        {
            detail = "";
            IPAddress ip;
            if (!IPAddress.TryParse(address, out ip) || ip.AddressFamily != AddressFamily.InterNetworkV6)
            {
                detail = "地址不是合法的 IPv6：" + address;
                return false;
            }

            Socket listener = null;
            try
            {
                listener = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
                listener.SetSocketOption(SocketOptionLevel.IPv6, SocketOptionName.IPv6Only, true);
                listener.Bind(new IPEndPoint(ip, port));
                listener.Listen(1);
                int actual = ((IPEndPoint)listener.LocalEndPoint).Port;

                using (var client = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp))
                {
                    var connectTask = client.ConnectAsync(ip, actual);
                    if (!connectTask.Wait(3000))
                    {
                        detail = "自连超时：连不上 " + FormatEndpoint(ip.ToString(), actual);
                        return false;
                    }

                    var acceptTask = listener.AcceptAsync();
                    if (!acceptTask.Wait(3000))
                    {
                        detail = "自连超时：监听侧没有收到连接";
                        return false;
                    }

                    using (Socket accepted = acceptTask.Result)
                    {
                        byte[] payload = { 0x5A };
                        client.Send(payload);
                        byte[] buffer = new byte[1];
                        accepted.ReceiveTimeout = 2000;
                        int read = accepted.Receive(buffer);
                        detail = read == 1 && buffer[0] == 0x5A
                            ? $"自连成功：{FormatEndpoint(ip.ToString(), actual)}，收发 1 字节正常"
                            : "自连成功但回环数据不一致";
                        return read == 1 && buffer[0] == 0x5A;
                    }
                }
            }
            catch (Exception ex)
            {
                detail = "自连失败：" + ex.GetType().Name + "：" + ex.Message;
                return false;
            }
            finally
            {
                try { listener?.Dispose(); } catch { /* 忽略 */ }
            }
        }

        #endregion

        #region 人读摘要

        /// <summary>多行摘要，自检与诊断面板共用。</summary>
        public static string Describe()
        {
            var sb = new StringBuilder();
            List<Ipv6AddressInfo> all = Snapshot();
            Ipv6Readiness readiness = Readiness;

            sb.AppendLine($"就绪度：{readiness}（{ReadinessText(readiness)}）");
            sb.AppendLine($"IPv6 单播地址：{all.Count} 个（其中全局 {all.Count(x => x.IsGlobal)} 个，"
                          + $"临时 {all.Count(x => x.IsTemporary)} 个，虚拟网卡 {all.Count(x => x.IsVirtual)} 个）");
            if (all.Count > 0)
            {
                sb.AppendLine("明细：");
                foreach (Ipv6AddressInfo item in all)
                    sb.AppendLine("  " + item);
            }

            Ipv6AddressInfo best = Pick();
            if (best != null)
            {
                sb.AppendLine($"建议发布：{best.Address}（{best.InterfaceName}，/{best.PrefixLength}，{best.PrefixOrigin}）");
                sb.AppendLine($"邀请直连串：{FormatEndpoint(best.Address, 25565)}");
            }
            else
            {
                sb.AppendLine("建议发布：无（没有可用的稳定全局地址）");
            }

            sb.Append("下一步：").AppendLine(Advice(readiness));
            return sb.ToString().TrimEnd();
        }

        private static string ReadinessText(Ipv6Readiness readiness)
        {
            switch (readiness)
            {
                case Ipv6Readiness.Ready: return "可作为公网入口";
                case Ipv6Readiness.OnlyTemporary: return "只有临时地址，不能发布";
                case Ipv6Readiness.OnlyUniqueLocal: return "只有内网地址";
                case Ipv6Readiness.OnlyLinkLocal: return "只有链路本地地址";
                default: return "本机没有启用 IPv6";
            }
        }

        /// <summary>按就绪度给出下一步动作，直接显示给用户。</summary>
        public static string Advice(Ipv6Readiness readiness)
        {
            switch (readiness)
            {
                case Ipv6Readiness.Ready:
                    return "先做一次外网回连验证；通了就能把地址直接发给朋友。";
                case Ipv6Readiness.OnlyTemporary:
                    return "本机只拿到临时地址，地址会频繁变化。可在「网络适配器 → IPv6 → 属性」里关闭临时地址，或改由路由器下发稳定后缀。";
                case Ipv6Readiness.OnlyUniqueLocal:
                    return "本机只有内网 IPv6（fd00::/8）。如果此时还能打开纯 IPv6 网站，说明光猫/路由器在做 NAT66 地址转换，"
                           + "入站不可达——需要把路由器改成「前缀委派 + 路由通告」模式，而不是 NAT66。";
                case Ipv6Readiness.OnlyLinkLocal:
                    return "光猫/路由器未下发公网 IPv6 前缀，请联系运营商确认已开通 IPv6，并在路由器里开启 IPv6。";
                default:
                    return "本机未启用 IPv6 协议栈，可在「网络适配器属性」里勾选 IPv6，或确认系统未被优化工具关闭。";
            }
        }

        #endregion

        #region 内部判定

        private static string Normalize(IPAddress ip)
        {
            // 去掉 %zone 后缀，避免把链路本地的作用域号带进分享串
            return new IPAddress(ip.GetAddressBytes()).ToString();
        }

        private static bool IsGlobalUnicast(IPAddress ip)
        {
            byte[] bytes = ip.GetAddressBytes();
            if (bytes.Length != 16)
                return false;
            // 2000::/3
            return (bytes[0] & 0xE0) == 0x20;
        }

        private static bool IsUniqueLocal(IPAddress ip)
        {
            byte[] bytes = ip.GetAddressBytes();
            if (bytes.Length != 16)
                return false;
            // fc00::/7
            return (bytes[0] & 0xFE) == 0xFC;
        }

        private static bool IsTransition(IPAddress ip)
        {
            byte[] bytes = ip.GetAddressBytes();
            if (bytes.Length != 16)
                return false;
            // Teredo 2001::/32
            if (bytes[0] == 0x20 && bytes[1] == 0x01 && bytes[2] == 0x00 && bytes[3] == 0x00)
                return true;
            // 6to4 2002::/16
            if (bytes[0] == 0x20 && bytes[1] == 0x02)
                return true;
            // IPv4 映射 / 兼容
            return ip.IsIPv4MappedToIPv6;
        }

        private static bool IsVirtualNic(NetworkInterface nic)
        {
            if (nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                return true;
            string text = ((nic.Name ?? "") + " " + (nic.Description ?? "")).ToLowerInvariant();
            return VirtualKeywords.Any(k => text.Contains(k));
        }

        /// <summary>
        /// 评分：只为了让「最可能可用的那个」排在最前，不参与是否可用的判定。
        /// 全局 +50、稳定 +30、物理网卡 +15、有网关 +10、SLAAC +5、前缀 64 +3。
        /// </summary>
        private static int Score(Ipv6AddressInfo item)
        {
            int score = 0;
            if (item.IsGlobal) score += 50;
            else if (item.IsUniqueLocal) score += 10;
            if (!item.IsTemporary) score += 30;
            if (!item.IsVirtual) score += 15;
            if (item.HasGateway) score += 10;
            if (item.PrefixOrigin == "RouterAdvertisement") score += 5;
            if (item.PrefixLength == 64) score += 3;
            if (item.InterfaceUp) score += 5;
            if (item.IsTransition) score -= 100;
            return score;
        }

        #endregion
    }
}