using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using MeloongCore;

namespace PCL
{
    /// <summary>
    /// 本机 IPv6 入口能力自检（<c>--link-ipv6-test</c>，纯离线为主）。
    /// <para>
    /// 走一遍「枚举分类 → 选最佳地址 → 双栈绑定 → 地址自连 → 就绪度结论」，
    /// 用来确认这套判定在真实网卡上给出的结果与系统实际配置一致。
    /// 最后一项「出站 IPv6 联网」是可选探针，失败只记录不判失败（没网也必须能跑完）。
    /// </para>
    /// </summary>
    internal static class ModLinkIpv6SelfTest
    {

        public static void Run()
        {
            var lines = new List<string>();
            lines.Add("本机 IPv6 入口自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            try
            {
                RunCore(lines);
            }
            catch (Exception ex)
            {
                lines.Add("[!] 自检未捕获异常：" + ex);
                Logger.Warn(ex, "[Ipv6Test] 自检异常");
            }
            finally
            {
                Write(lines);
            }
        }

        private static void RunCore(List<string> lines)
        {
            // [0] 网卡与地址清单
            List<Ipv6AddressInfo> all = ModLinkIpv6.Snapshot();
            lines.Add($"[0] 枚举到 IPv6 单播地址 {all.Count} 个");
            foreach (Ipv6AddressInfo item in all)
                lines.Add("    " + item);

            // [1] 就绪度
            Ipv6Readiness readiness = ModLinkIpv6.Readiness;
            lines.Add($"[1] 就绪度：{readiness}；建议：{ModLinkIpv6.Advice(readiness)}");

            // [2] 最佳地址与分享串
            Ipv6AddressInfo best = ModLinkIpv6.Pick();
            if (best == null)
            {
                lines.Add("[2] 最佳地址：无（没有可发布的稳定全局地址）");
            }
            else
            {
                lines.Add($"[2] 最佳地址：{best.Address}（{best.InterfaceName}，/{best.PrefixLength}，{best.PrefixOrigin}，"
                          + $"网关={best.HasGateway}）");
                lines.Add($"    分享串：{ModLinkIpv6.ShareAddress(25565)}");
            }

            // [3] 双栈绑定
            bool dualOk = ModLinkIpv6.TryDualStackBind(0, out int dualPort, out string dualDetail);
            lines.Add($"[3] 双栈绑定：{dualOk}；{dualDetail}");

            // [4] 地址自连（优先用最佳地址；没有就退到任意链路本地地址，验证协议栈本身）
            string target = best?.Address;
            if (string.IsNullOrEmpty(target))
            {
                Ipv6AddressInfo fallback = all.Find(x => x.IsLinkLocal) ?? all.Find(x => !x.IsGlobal);
                target = fallback?.Address;
            }

            if (string.IsNullOrEmpty(target))
            {
                lines.Add("[4] 地址自连：跳过（本机没有可用于绑定的 IPv6 地址）");
            }
            else
            {
                bool selfOk = ModLinkIpv6.TrySelfConnect(target, 0, out string selfDetail);
                lines.Add($"[4] 地址自连：{selfOk}；{selfDetail}");
            }

            // [5] 格式校验：方括号与 zone 后缀
            lines.Add($"[5] 分享串格式：{ModLinkIpv6.FormatEndpoint("240e:3b0:1:2::5%12", 25565)}"
                      + "（预期去掉 %12 并加方括号）");

            // [6] 可选：出站 IPv6 联网（没网不算失败）
            bool? outboundOk = TryOutboundIpv6(out string outboundText);
            lines.Add("[6] 出站 IPv6 联网（可选）：" + outboundText);

            // [7] 拓扑判定：出站通、但本机没有公网地址，就是 NAT66（入站必墙）
            lines.Add("[7] 拓扑判定：" + Topology(readiness, outboundOk));

            // [8] 结论
            lines.Add("[8] 结论：" + Verdict(readiness, dualOk));
        }

        /// <summary>
        /// 可选探针：访问只提供 AAAA 记录的纯 IPv6 站点。
        /// 返回 true = 出站可用，false = 明确失败，null = 超时/不确定（不据此下结论）。
        /// </summary>
        private static bool? TryOutboundIpv6(out string detail)
        {
            string[] endpoints =
            {
                "https://api6.ipify.org",
                "https://ipv6.ip.sb/ip"
            };
            string lastError = "";
            bool sawTimeout = false;

            foreach (string endpoint in endpoints)
            {
                try
                {
                    using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(6) })
                    {
                        string text = client.GetStringAsync(endpoint).GetAwaiter().GetResult().Trim();
                        IPAddress parsed;
                        if (IPAddress.TryParse(text, out parsed)
                            && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                        {
                            detail = $"成功，出口地址 {text}（来源 {endpoint}）";
                            return true;
                        }
                        lastError = "返回内容不是 IPv6：" + text;
                    }
                }
                catch (TaskCanceledException)
                {
                    sawTimeout = true;
                    lastError = "请求超时（" + endpoint + "）";
                }
                catch (Exception ex)
                {
                    lastError = ex.GetType().Name + "：" + ex.Message + "（" + endpoint + "）";
                }
            }

            detail = sawTimeout ? "未验证（超时）：" + lastError : "失败：" + lastError;
            return sawTimeout ? (bool?)null : false;
        }

        /// <summary>
        /// 拓扑判定：把「本机地址类别」与「出站是否可用」两个事实合起来，判出家庭网的真实形态。
        /// 出站通但本机没有公网地址 = NAT66，这是国内家庭网最常见、也最容易被误判成「IPv6 已就绪」的情况。
        /// </summary>
        private static string Topology(Ipv6Readiness readiness, bool? outboundOk)
        {
            if (readiness == Ipv6Readiness.Ready)
                return "直连型（本机持公网 IPv6，入站是否放行取决于光猫/路由器防火墙）。";
            if (readiness == Ipv6Readiness.OnlyTemporary)
                return "地址存在但都是临时地址，拓扑不明（先把稳定后缀配出来）。";
            if (outboundOk == null)
                return "出站未验证（探针超时），拓扑无法判断——本机只有内网地址，大概率是 NAT66，但需联网后再判。";
            if (outboundOk == false)
                return "无 IPv6 出站（可能运营商未开通，或当前网络不支持 IPv6）。";
            return "NAT66（出站 IPv6 可用，但本机只有内网地址，入站不可达——发给朋友的地址必然连不进来）。";
        }

        private static string Verdict(Ipv6Readiness readiness, bool dualStackOk)
        {
            if (readiness == Ipv6Readiness.Ready && dualStackOk)
                return "本机具备公网 IPv6 入口条件，下一步只需外网回连验证。";
            if (readiness == Ipv6Readiness.Ready)
                return "地址条件满足，但双栈监听失败，需要检查端口占用或系统策略。";
            if (readiness == Ipv6Readiness.NoStack)
                return "本机未启用 IPv6，无法作为 IPv6 入口；应先恢复协议栈。";
            return "本机有 IPv6 但还不能直接发布（" + readiness + "），按建议项处理后再跑一次。";
        }

        private static void Write(List<string> lines)
        {
            try
            {
                DirectoryUtils.Create(Paths.Base + @"PCL\");
                File.WriteAllText(Paths.Base + @"PCL\link-ipv6-test.txt",
                    string.Join("\r\n", lines), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[Ipv6Test] 报告写入失败");
            }
            foreach (string line in lines) Logger.Info("[Ipv6Test] " + line);
        }
    }
}