using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading;
using System.Threading.Tasks;
using MeloongCore;

namespace PCL
{

    /// <summary>本机端口监听状态。</summary>
    public enum LinkPortState
    {
        /// <summary>查询失败。</summary>
        Unknown,
        /// <summary>没有任何进程监听的该端口——服务端还没起来，或端口填错了。</summary>
        NotListening,
        /// <summary>只监听回环地址（127.0.0.1 / ::1），外面永远进不来。</summary>
        LoopbackOnly,
        /// <summary>只监听 IPv4，IPv6 玩家进不来。</summary>
        V4Only,
        /// <summary>已在 IPv6 上监听，具备被外网 IPv6 访问的前提。</summary>
        V6Ready
    }

    /// <summary>端口监听画像。</summary>
    public sealed class LinkPortReport
    {
        public LinkPortState State = LinkPortState.Unknown;
        /// <summary>该端口的全部监听端点，如 <c>[::]:25565</c>。</summary>
        public List<string> Endpoints = new List<string>();
        public bool HasV6Any;
        public bool HasV4Any;
        public bool HasV6Specific;
        public string Detail = "";

        public override string ToString()
        {
            if (State == LinkPortState.Unknown)
                return "端口监听：无法查询（" + Detail + "）";
            if (Endpoints.Count == 0)
                return "端口监听：" + State.ToString() + "（无监听端点）";
            return "端口监听：" + State + "（" + string.Join("、", Endpoints) + "）";
        }
    }

    /// <summary>开服入口的最终判定位。从「打了也白打」到「可以发地址」排列。</summary>
    public enum LinkSetupVerdict
    {
        /// <summary>端口没在监听。先开服。</summary>
        NotListening,
        /// <summary>只监听回环，本机外都进不来。</summary>
        LoopbackOnly,
        /// <summary>只监听 IPv4，IPv6 玩家进不来。</summary>
        V4Only,
        /// <summary>本机没有可发布的公网 IPv6 地址。</summary>
        NoPublicAddress,
        /// <summary>确认 NAT66：出站能用，入站不可达。</summary>
        Nat66,
        /// <summary>有公网地址，但外网回连失败，且本机还没为端口放行——第一嫌疑是 Windows 防火墙。</summary>
        FirewallSuspect,
        /// <summary>防火墙已放行（或本来就关着）但外网仍进不来，剩下的只可能是光猫/运营商。</summary>
        BlockedElsewhere,
        /// <summary>有公网地址，但没有外部证据，只能算「疑似可用」。</summary>
        Unverified,
        /// <summary>外部回连成功，地址可以发给朋友。</summary>
        Ready
    }

    /// <summary>一次开服入口自检的完整结果。</summary>
    public sealed class LinkEntryResult
    {
        public int Port;
        public LinkPortReport Listening;
        public Ipv6AddressInfo Address;
        public StunProbeResult Stun;
        public Ipv6NatVerdict Nat = Ipv6NatVerdict.Unknown;
        public string NatDetail = "";
        public FirewallReport Firewall;
        public DdnsResult Ddns;
        public CallbackProbeResult Callback;
        public LinkSetupVerdict Verdict = LinkSetupVerdict.NoPublicAddress;
        public string Summary = "";
        /// <summary>可直接贴给朋友的连接串（域名优先，其次 <c>[地址]:端口</c>）。</summary>
        public string ShareEndpoint = "";
        /// <summary>分享用的是域名还是字面地址。</summary>
        public bool ShareIsDomain;
        /// <summary>执行过程，供界面与自检展示。</summary>
        public List<string> Steps = new List<string>();
        /// <summary>按优先级排好的下一步动作。</summary>
        public List<string> Actions = new List<string>();
        /// <summary>给朋友的接入说明原文。</summary>
        public string FriendNote = "";

        /// <summary>是否已经到了「值得把地址发出去」的程度。</summary>
        public bool Shareable
        {
            get { return Verdict == LinkSetupVerdict.Ready || Verdict == LinkSetupVerdict.Unverified; }
        }
    }

    /// <summary>
    /// 开服入口的一键自检（Phase 4）。
    /// <para>
    /// 把前面三个阶段的零件串成一条判定链：<b>端口有没有在 IPv6 上监听 → 本机有没有公网地址 →
    /// 中间有没有 NAT66 → 防火墙放没放行 → 外面到底连不连得上</b>，最后给出一个可执行的结论。
    /// </para>
    /// <para>
    /// <b>必须说清的能力边界</b>：本机只能看到「自己发出的包」和「本机的配置」，看不到「别人的包有没有到光猫」。
    /// 所以「防火墙之后是光猫还是运营商」这一步是<b>排除法</b>，不是实测——防火墙确定放行、端口确定在听、
    /// 地址确定是公网、外部回连确定失败，剩下两个嫌疑无法在本机进一步区分。任何声称能自动区分两者的判断都是猜。
    /// </para>
    /// </summary>
    public static class ModLinkSetup
    {

        #region 端口监听

        /// <summary>查询本机某端口的监听端点。纯托管实现，不启动任何外部进程。</summary>
        public static LinkPortReport ProbePort(int port)
        {
            var report = new LinkPortReport();
            IPEndPoint[] listeners;
            try
            {
                listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners();
            }
            catch (Exception ex)
            {
                report.Detail = ex.GetType().Name + "：" + ex.Message;
                return report;
            }

            foreach (IPEndPoint ep in listeners)
            {
                if (ep.Port != port)
                    continue;
                IPAddress addr = ep.Address;
                if (addr.Equals(IPAddress.IPv6Any))
                    report.HasV6Any = true;
                else if (addr.Equals(IPAddress.Any))
                    report.HasV4Any = true;
                else if (addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !IPAddress.IsLoopback(addr))
                    report.HasV6Specific = true;
            }

            // 端点文本统一成人读形式：[地址]:端口
            report.Endpoints = listeners.Where(x => x.Port == port)
                .Select(x => "[" + x.Address + "]:" + port)
                .Distinct()
                .ToList();

            bool anyV6 = report.HasV6Any || report.HasV6Specific;
            bool anyV4 = report.HasV4Any;
            if (report.Endpoints.Count == 0)
                report.State = LinkPortState.NotListening;
            else if (anyV6)
                report.State = LinkPortState.V6Ready;
            else if (anyV4)
                report.State = LinkPortState.V4Only;
            else
                report.State = LinkPortState.LoopbackOnly;

            return report;
        }

        #endregion

        #region 编排

        /// <summary>
        /// 跑一遍完整自检。
        /// <para>
        /// <paramref name="includeDdns"/> / <paramref name="includeProbe"/> 为 false 时跳过对应联网步骤，
        /// 用于离线环境与「只想看本地结论」的场景。
        /// </para>
        /// </summary>
        public static async Task<LinkEntryResult> RunAsync(int port, bool includeDdns = true,
            bool includeProbe = true, TimeSpan? probeTimeout = null, CancellationToken token = default)
        {
            var result = new LinkEntryResult { Port = port == 0 ? 25565 : port };

            // ① 端口监听
            result.Listening = ProbePort(result.Port);
            result.Steps.Add("[1] " + result.Listening);

            // ② 本机地址
            result.Address = ModLinkIpv6.Pick();
            // 测试专用：用指定地址代替真实地址（本机没有公网地址时也能验证后续链路）。
            // 一旦覆写，STUN 判定必须跳过——假地址和真实出口地址必然对不上，硬判会得出错误的 NAT66。
            string forced = (Environment.GetEnvironmentVariable("PCL_LINK_FORCE_ADDRESS") ?? "").Trim();
            bool forcedAddress = forced.Length > 0;
            if (forcedAddress)
            {
                result.Address = new Ipv6AddressInfo
                {
                    Address = forced, IsGlobal = true, InterfaceUp = true,
                    InterfaceName = "测试覆写", PrefixLength = 64
                };
            }
            result.Steps.Add("[2] 发布地址：" + (result.Address == null
                ? "无（就绪度 " + ModLinkIpv6.Readiness + "）"
                : result.Address.Address + "（" + result.Address.InterfaceName + " /"
                  + result.Address.PrefixLength + "）" + (forcedAddress ? " [测试覆写]" : "")));

            // ③ NAT66 判定（STUN，不需要自建服务）
            if (result.Address != null && !forcedAddress)
            {
                try
                {
                    result.Stun = ModLinkIpv6Probe.QueryWithFallback(TimeSpan.FromSeconds(4));
                    result.Nat = ModLinkIpv6Probe.Classify(result.Stun, out string natDetail);
                    result.NatDetail = natDetail;
                    result.Steps.Add("[3] NAT 判定：" + result.Nat + "（" + result.Stun + "）");
                }
                catch (Exception ex)
                {
                    result.NatDetail = ex.GetType().Name + "：" + ex.Message;
                    result.Steps.Add("[3] NAT 判定：查询异常（" + result.NatDetail + "）");
                }
            }
            else
            {
                result.Steps.Add("[3] NAT 判定：跳过（" + (forcedAddress ? "测试覆写地址" : "没有可发布的地址") + "）");
            }

            // ④ 防火墙
            result.Firewall = ModLinkFirewall.Inspect(result.Port);
            result.Steps.Add("[4] " + result.Firewall);

            // ⑤ DDNS（仅在地址与配置都齐备时）
            DdnsConfig ddnsConfig = includeDdns ? ModLinkDdns.LoadConfig() : new DdnsConfig();
            if (includeDdns && result.Address != null && ddnsConfig.IsUsable)
            {
                try
                {
                    ModLinkDdns.Configure(ddnsConfig);
                    result.Ddns = await ModLinkDdns.PublishAsync(result.Address.Address, token).ConfigureAwait(false);
                    result.Steps.Add("[5] DDNS：" + result.Ddns);
                }
                catch (Exception ex)
                {
                    result.Ddns = new DdnsResult { Ok = false, Detail = ex.GetType().Name + "：" + ex.Message };
                    result.Steps.Add("[5] DDNS：" + result.Ddns);
                }
            }
            else
            {
                result.Steps.Add("[5] DDNS：跳过（"
                                 + (!includeDdns ? "调用方关闭" : result.Address == null ? "没有可发布地址" : "未配置")
                                 + "）");
            }

            // ⑥ 回连探测（唯一能证明「真的能进」的证据）
            string endpoint = result.Address == null
                ? ""
                : ModLinkIpv6.FormatEndpoint(result.Address.Address, result.Port);
            // 测试专用：把探测端点换成可本地回环的目标，验证「提交 → 轮询 → 结论」整条链路
            string endpointOverride = (Environment.GetEnvironmentVariable("PCL_LINK_PROBE_ENDPOINT") ?? "").Trim();
            if (endpointOverride.Length > 0)
                endpoint = endpointOverride;
            string probeBase = includeProbe ? ModLinkIpv6Probe.ProbeBaseUrl() : "";
            if (!string.IsNullOrWhiteSpace(probeBase) && !string.IsNullOrEmpty(endpoint))
            {
                try
                {
                    result.Callback = await ModLinkIpv6Probe.QueryCallbackAsync(probeBase, endpoint,
                        probeTimeout ?? TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    result.Callback = new CallbackProbeResult
                    {
                        Detail = ex.GetType().Name + "：" + ex.Message
                    };
                }
                result.Steps.Add("[6] " + result.Callback);
            }
            else
            {
                result.Callback = new CallbackProbeResult
                {
                    Skipped = true,
                    Detail = !includeProbe ? "调用方关闭" : string.IsNullOrWhiteSpace(probeBase) ? "未配置 PCL_IPV6_PROBE_URL" : "没有可探测地址"
                };
                result.Steps.Add("[6] " + result.Callback);
            }

            // ⑦ 归纳
            result.Verdict = Judge(result, out string summary);
            result.Summary = summary;
            result.Steps.Add("[7] 结论：" + result.Verdict + " —— " + summary);

            BuildShare(result, ddnsConfig);
            BuildActions(result);
            return result;
        }

        #endregion

        #region 判定

        /// <summary>按「先看能不能发，再看为什么发不了」的顺序给出判定。</summary>
        internal static LinkSetupVerdict Judge(LinkEntryResult r, out string summary)
        {
            if (r.Listening.State == LinkPortState.NotListening)
            {
                summary = "端口 " + r.Port + " 没有任何进程在监听，先把服务端开起来。";
                return LinkSetupVerdict.NotListening;
            }
            if (r.Listening.State == LinkPortState.LoopbackOnly)
            {
                summary = "端口只监听在回环地址上，只有本机能连。检查服务端配置里的 server-ip / bind 地址，必须留空或填 [::]。";
                return LinkSetupVerdict.LoopbackOnly;
            }
            if (r.Listening.State == LinkPortState.V4Only)
            {
                summary = "端口只监听 IPv4，IPv6 玩家进不来。服务端需要双栈监听（留空绑定地址或填 [::]）。";
                return LinkSetupVerdict.V4Only;
            }

            if (r.Address == null)
            {
                summary = "本机没有可发布的公网 IPv6 地址（就绪度 " + ModLinkIpv6.Readiness + "），IPv6 直连这条路走不通。";
                return LinkSetupVerdict.NoPublicAddress;
            }

            if (r.Nat == Ipv6NatVerdict.Nat66)
            {
                summary = "检测到 NAT66：出站有公网地址，但入站被地址转换挡住，本机无法做入口。";
                return LinkSetupVerdict.Nat66;
            }

            if (r.Callback != null && !r.Callback.Skipped && !r.Callback.Pending)
            {
                if (r.Callback.Ok)
                {
                    summary = "外部回连成功（" + r.Callback.RttMs + " ms），地址可以直接发出去。";
                    return LinkSetupVerdict.Ready;
                }

                // 回连明确失败：先用「我们自己有没有放行」区分第一层
                bool firewallOpen = !r.Firewall.Available
                                    || !r.Firewall.CurrentProfileEnabled
                                    || r.Firewall.OurRuleExists;
                if (!firewallOpen)
                {
                    summary = "本机地址是公网的，但外网连不进来，且还没有为本端口放行——第一嫌疑是 Windows 防火墙。";
                    return LinkSetupVerdict.FirewallSuspect;
                }

                summary = "防火墙这一层已排除（" + (r.Firewall.OurRuleExists ? "已放行" : "防火墙未开启")
                          + "），但外网仍连不进来，剩下的嫌疑在光猫入站策略或运营商侧。";
                return LinkSetupVerdict.BlockedElsewhere;
            }

            summary = "本机地址是公网的，但没有外部回连证据，只能算疑似可用（" + (r.Callback?.Detail ?? "无探测服务") + "）。";
            return LinkSetupVerdict.Unverified;
        }

        #endregion

        #region 分享串与动作

        private static void BuildShare(LinkEntryResult r, DdnsConfig ddnsConfig)
        {
            if (r.Address == null)
                return;

            if (ddnsConfig != null && ddnsConfig.IsUsable && r.Ddns != null && r.Ddns.Ok
                && !string.IsNullOrWhiteSpace(ddnsConfig.RecordName))
            {
                r.ShareEndpoint = ddnsConfig.RecordName + ":" + r.Port;
                r.ShareIsDomain = true;
            }
            else
            {
                r.ShareEndpoint = ModLinkIpv6.FormatEndpoint(r.Address.Address, r.Port);
                r.ShareIsDomain = false;
            }

            r.FriendNote = "服务器地址：" + r.ShareEndpoint + "\r\n"
                           + "在《我的世界》Java 版 → 多人游戏 → 添加服务器，地址填上面这串。\r\n"
                           + (r.ShareIsDomain
                               ? "这是域名，房主换地址后会自动更新，不用重新发。\r\n"
                               : "这是 IPv6 地址，你的网络必须支持 IPv6 才能连（手机流量一般可以）。\r\n")
                           + (r.Verdict == LinkSetupVerdict.Unverified
                               ? "注意：房主还没做外网回连验证，如果连不上请告知房主。"
                               : "");
        }

        private static void BuildActions(LinkEntryResult r)
        {
            var actions = new List<string>();
            switch (r.Verdict)
            {
                case LinkSetupVerdict.NotListening:
                    actions.Add("先启动服务端；确认端口填的是 " + r.Port);
                    break;
                case LinkSetupVerdict.LoopbackOnly:
                    actions.Add("服务端配置里的 server-ip（或 bind 地址）改为留空，让它监听所有地址");
                    break;
                case LinkSetupVerdict.V4Only:
                    actions.Add("让服务端监听 IPv6：server-ip 留空或填 [::]，并确认 JVM 参数没有禁用 IPv6");
                    break;
                case LinkSetupVerdict.NoPublicAddress:
                    actions.Add("联系宽带运营商确认是否下发 IPv6（移动/联通/电信大多已默认开启）");
                    actions.Add("检查光猫是否开启了 IPv6 并允许前缀下发（不是 NAT66 模式）");
                    actions.Add("以上都不行时走中转方案（VPS 反向隧道），可达性 100%");
                    break;
                case LinkSetupVerdict.Nat66:
                    actions.Add("光猫在做 NAT66，需要改成桥接 + 路由器 PPPoE 拨号，或开启 IPv6 透传/前缀委派");
                    actions.Add("改不动光猫时走中转方案");
                    break;
                case LinkSetupVerdict.FirewallSuspect:
                    actions.Add(r.Firewall.Elevated
                        ? "执行放行：" + ModLinkFirewall.AddCommand(r.Port)
                        : "以管理员身份重新运行后放行，或手动执行：" + ModLinkFirewall.AddCommand(r.Port));
                    actions.Add("另外确认当前网络位置：公用网络下策略最严，家用 Wi-Fi 建议改成「专用网络」");
                    break;
                case LinkSetupVerdict.BlockedElsewhere:
                    actions.Add("登录光猫/路由器管理页，找到「IPv6 防火墙 / 入站规则」并放行 TCP " + r.Port);
                    actions.Add("部分光猫默认「高等级防护」会拦掉全部入站，需要调到「中」或自定义放行");
                    actions.Add("仍不通则可能是运营商侧过滤入站，只能走中转方案");
                    break;
                case LinkSetupVerdict.Unverified:
                    actions.Add("配置探测服务（PCL_IPV6_PROBE_URL）做一次外网回连，才能把「疑似」变成「确认」");
                    actions.Add("或者让朋友现在试着连一次，能进就是通的");
                    break;
                case LinkSetupVerdict.Ready:
                    actions.Add("把地址发给朋友即可；房主 IP 变化后由 DDNS 自动维护（若已配置）");
                    break;
            }
            r.Actions = actions;
        }

        #endregion

        #region 文案

        /// <summary>完整报告文本，自检与日志共用。</summary>
        public static string Describe(LinkEntryResult r)
        {
            var sb = new System.Text.StringBuilder();
            foreach (string step in r.Steps)
                sb.AppendLine(step);
            sb.AppendLine("[8] 分享串：" + (string.IsNullOrEmpty(r.ShareEndpoint) ? "(无)" : r.ShareEndpoint)
                          + (r.ShareIsDomain ? "（域名）" : "（字面地址）"));
            if (r.Actions.Count > 0)
            {
                sb.AppendLine("[9] 下一步：");
                foreach (string action in r.Actions)
                    sb.AppendLine("    - " + action);
            }
            return sb.ToString().TrimEnd();
        }

        #endregion
    }
}
