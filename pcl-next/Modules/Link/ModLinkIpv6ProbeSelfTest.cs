using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MeloongCore;

namespace PCL
{

    /// <summary>
    /// IPv6 外网可达性自检（<c>--link-ipv6-probe-test</c>）。
    /// <para>
    /// 三段：① 逐个 STUN 服务器查映射地址；② 与本机地址比对判 NAT66；③ 若配置了
    /// <c>PCL_IPV6_PROBE_URL</c> 则跑一次真实回连探测。没有配置探测服务时第③段自动跳过，
    /// 不算失败——自检的核心目标是证明「判定逻辑在真实网络上说得通」。
    /// </para>
    /// </summary>
    internal static class ModLinkIpv6ProbeSelfTest
    {

        public static void Run()
        {
            var lines = new List<string>();
            lines.Add("IPv6 外网可达性自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));

            // 自检是同步入口，内部要跑异步探测，这里统一用 GetAwaiter().GetResult()
            try
            {
                RunCore(lines).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                lines.Add("[!] 自检未捕获异常：" + ex);
                Logger.Warn(ex, "[Ipv6ProbeTest] 自检异常");
            }
            finally
            {
                Write(lines);
            }
        }

        private static async Task RunCore(List<string> lines)
        {
            // [0] 本机状态
            Ipv6AddressInfo best = ModLinkIpv6.Pick();
            Ipv6Readiness readiness = ModLinkIpv6.Readiness;
            lines.Add($"[0] 本机就绪度：{readiness}；候选地址：{(best == null ? "无" : best.Address)}");

            // [1] 逐个 STUN 服务器
            lines.Add("[1] STUN 反射：");
            StunProbeResult firstOk = null;
            foreach (string server in ModLinkIpv6Probe.DefaultStunServers)
            {
                int colon = server.LastIndexOf(':');
                if (colon <= 0)
                    continue;
                string host = server.Substring(0, colon);
                if (!int.TryParse(server.Substring(colon + 1), out int port))
                    continue;

                StunProbeResult probe = ModLinkIpv6Probe.Query(host, port, TimeSpan.FromSeconds(3));
                lines.Add("    " + probe);
                if (probe.Ok && firstOk == null)
                    firstOk = probe;
            }

            if (firstOk == null)
            {
                lines.Add("[1] 结论：没有任何 STUN 服务器给出 IPv6 映射，无法做反射判定（可先查出站 UDP 是否被封）");
            }

            // [2] NAT66 判定（以本次查询的真实源地址为基准）
            string natDetail;
            Ipv6NatVerdict nat = ModLinkIpv6Probe.Classify(firstOk, out natDetail);
            lines.Add($"[2] NAT 形态：{nat}；{natDetail}");

            // [2b] 要发布的地址是否落在公网侧看到的 /64 里
            if (best != null)
            {
                bool publishOk = ModLinkIpv6Probe.PublishMatches(firstOk, best.Address, out string publishDetail);
                lines.Add($"[2b] 发布地址归属：{publishOk}；{publishDetail}");
            }
            else
            {
                lines.Add("[2b] 发布地址归属：跳过（本机没有公网候选地址）");
            }

            // [3] 回连探测（可选）
            string baseUrl = ModLinkIpv6Probe.ProbeBaseUrl();
            // 测试覆写：允许在没有公网地址的机器上验证「客户端解析 + 服务端回报」这条链路，
            // 只在自检里生效，正式逻辑永远走 Pick() 得到的真实地址。
            string overrideEndpoint = Environment.GetEnvironmentVariable("PCL_IPV6_PROBE_ENDPOINT") ?? "";
            string endpoint = !string.IsNullOrWhiteSpace(overrideEndpoint)
                ? overrideEndpoint.Trim()
                : (best == null ? "" : ModLinkIpv6.FormatEndpoint(best.Address, 25565));
            bool overridden = !string.IsNullOrWhiteSpace(overrideEndpoint);

            CallbackProbeResult callback;
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrEmpty(endpoint))
            {
                callback = new CallbackProbeResult
                {
                    Skipped = true,
                    Detail = string.IsNullOrWhiteSpace(baseUrl)
                        ? "未配置 PCL_IPV6_PROBE_URL"
                        : "本机没有可发布的公网地址"
                };
                lines.Add("[3] " + callback);
            }
            else
            {
                lines.Add($"[3] 回连探测：提交 {endpoint}{(overridden ? "（测试覆写）" : "")} 到 {baseUrl}");
                callback = await ModLinkIpv6Probe.QueryCallbackAsync(baseUrl, endpoint, TimeSpan.FromSeconds(20))
                    .ConfigureAwait(false);
                lines.Add("[3] " + callback);
            }

            // [4] 综合结论
            if (overridden)
            {
                // 覆写时拓扑判定没有意义（地址不是本机真实出口），只验证协议链路
                lines.Add("[4] 结论：协议链路测试（覆写端点，跳过拓扑判定）"
                          + "；" + (callback.Ok ? "客户端解析与服务端回报一致" : "链路未通过：" + callback.Detail));
                lines.Add("[5] 下一步：去掉 PCL_IPV6_PROBE_ENDPOINT，在真实公网机上复跑一次即可得到正式结论。");
                return;
            }

            string publish = best == null ? "" : best.Address;
            ModLinkIpv6Probe.Verdict verdict = ModLinkIpv6Probe.Evaluate(firstOk, publish, callback, out string summary);
            lines.Add($"[4] 结论：{verdict}；{summary}");

            // [5] 给用户的下一步
            lines.Add($"[5] 下一步：{Advise(verdict)}");
        }

        private static string Advise(ModLinkIpv6Probe.Verdict verdict)
        {
            switch (verdict)
            {
                case ModLinkIpv6Probe.Verdict.Confirmed:
                    return "可以把地址直接发给朋友；建议同时配 DDNS，防止前缀变化。";
                case ModLinkIpv6Probe.Verdict.Blocked:
                    return "先在本机放行入站端口（netsh advfirewall 或安全中心防火墙），再查光猫的 IPv6 入站策略。";
                case ModLinkIpv6Probe.Verdict.LikelyPublic:
                    return "配置探测服务（见 tools/ipv6-probe）拿到确凿结果，未确认前不要对外分发地址。";
                case ModLinkIpv6Probe.Verdict.Nat66:
                    return "光猫在做 NAT66，入站不可能通；要么把路由器改成前缀委派模式，要么走中转通道。";
                default:
                    return "本机没有公网 IPv6，只能走中转；先确认运营商是否已开通 IPv6。";
            }
        }

        private static void Write(List<string> lines)
        {
            try
            {
                DirectoryUtils.Create(Paths.Base + @"PCL\");
                File.WriteAllText(Paths.Base + @"PCL\link-ipv6-probe-test.txt",
                    string.Join("\r\n", lines), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[Ipv6ProbeTest] 报告写入失败");
            }
            foreach (string line in lines) Logger.Info("[Ipv6ProbeTest] " + line);
        }
    }
}