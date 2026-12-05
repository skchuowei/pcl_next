using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using MeloongCore;

namespace PCL
{

    /// <summary>
    /// 开服入口自检（<c>--link-ipv6-setup-test</c>）。
    /// <para>
    /// 四段：① <b>归因矩阵</b>用合成数据逐条断言六种判定，不联网、不依赖本机网络条件；
    /// ② <b>端口探测</b>真的起监听再查，验证「未监听/仅回环/仅 v4/双栈」四种识别；
    /// ③ <b>防火墙读取</b>打印真实状态（不修改任何规则）；
    /// ④ <b>完整编排</b>跑一次 <see cref="ModLinkSetup.RunAsync"/>，DDNS 与回连按环境变量决定是否联网。
    /// </para>
    /// <para>
    /// 关键意义：判定逻辑是纯函数，必须能脱离网络单独验证——否则一旦网络条件变化，
    /// 「归因错了」和「环境变了」将无法区分。
    /// </para>
    /// </summary>
    internal static class ModLinkSetupSelfTest
    {

        public static void Run()
        {
            var lines = new List<string>();
            lines.Add("开服入口自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            try
            {
                RunCore(lines).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                lines.Add("[!] 自检未捕获异常：" + ex);
                Logger.Warn(ex, "[SetupTest] 自检异常");
            }
            finally
            {
                Write(lines);
            }
        }

        private static async Task RunCore(List<string> lines)
        {
            int port = ResolvePort();
            lines.Add("[0] 测试端口：" + port);

            // ① 归因矩阵（合成数据）
            lines.Add("[A] 归因矩阵（合成数据，不联网）：");
            int pass = 0, total = 0;
            foreach (Case c in BuildCases(port))
            {
                total++;
                LinkSetupVerdict actual = ModLinkSetup.Judge(c.Input, out string summary);
                bool ok = actual == c.Expect;
                if (ok) pass++;
                lines.Add($"    {(ok ? "通过" : "失败")}：期望 {c.Expect}，实际 {actual} —— {summary}");
            }
            lines.Add($"[A] 归因矩阵：{pass}/{total} 通过");

            // ② 端口探测（真实监听）
            lines.Add("[B] 端口探测（真实起监听）：");
            int portChecks = 0, portPass = 0;
            portChecks++; portPass += Assert(lines, "未监听", LinkPortState.NotListening,
                () => ModLinkSetup.ProbePort(FindClosedPort()).State);

            using (var v6 = Listen(IPAddress.IPv6Any))
            {
                int p = ((IPEndPoint)v6.LocalEndpoint).Port;
                portChecks++; portPass += Assert(lines, "[::] 双栈", LinkPortState.V6Ready,
                    () => ModLinkSetup.ProbePort(p).State);
            }

            using (var v6loop = Listen(IPAddress.IPv6Loopback))
            {
                int p = ((IPEndPoint)v6loop.LocalEndpoint).Port;
                portChecks++; portPass += Assert(lines, "[::1] 仅回环", LinkPortState.LoopbackOnly,
                    () => ModLinkSetup.ProbePort(p).State);
            }

            using (var v4 = Listen(IPAddress.Any))
            {
                int p = ((IPEndPoint)v4.LocalEndpoint).Port;
                portChecks++; portPass += Assert(lines, "0.0.0.0 仅 v4", LinkPortState.V4Only,
                    () => ModLinkSetup.ProbePort(p).State);
            }

            using (var v4loop = Listen(IPAddress.Loopback))
            {
                int p = ((IPEndPoint)v4loop.LocalEndpoint).Port;
                portChecks++; portPass += Assert(lines, "127.0.0.1 仅回环", LinkPortState.LoopbackOnly,
                    () => ModLinkSetup.ProbePort(p).State);
            }
            lines.Add($"[B] 端口探测：{portPass}/{portChecks} 通过");

            // ③ 防火墙读取（只读）
            lines.Add("[C] 防火墙：");
            FirewallReport fw = ModLinkFirewall.Inspect(port);
            lines.Add("    " + fw);
            lines.Add("    建议：" + ModLinkFirewall.Advice(fw, port));
            lines.Add("    放行命令：" + ModLinkFirewall.AddCommand(port));
            lines.Add("    回滚命令：" + ModLinkFirewall.DeleteCommand(port));
            lines.Add("    " + ModLinkFirewall.VerifyLookup(KnownRuleName()));

            // ④ 完整编排
            lines.Add("[D] 完整编排：");
            LinkEntryResult result = await ModLinkSetup.RunAsync(port).ConfigureAwait(false);
            foreach (string line in ModLinkSetup.Describe(result).Split('\n'))
                lines.Add("    " + line.TrimEnd('\r'));

            // ⑤ 给朋友的说明
            if (!string.IsNullOrEmpty(result.FriendNote))
            {
                lines.Add("[E] 给朋友的说明：");
                foreach (string line in result.FriendNote.Split('\n'))
                    lines.Add("    " + line.TrimEnd('\r'));
            }

            // ⑥ 结论
            bool allOk = pass == total && portPass == portChecks;
            lines.Add("[F] 结论：" + (allOk ? "本地判定链路全部通过" : "存在失败项，见上文")
                      + "；编排结论=" + result.Verdict);
        }

        /// <summary>一条归因用例：合成输入 → 期望判定。</summary>
        private sealed class Case
        {
            public LinkEntryResult Input;
            public LinkSetupVerdict Expect;
        }

        /// <summary>覆盖六种判定的合成场景。每种只改「决定结论的那一个变量」，其余保持正常。</summary>
        private static List<Case> BuildCases(int port)
        {
            var list = new List<Case>();

            // 1. 端口没监听
            list.Add(new Case
            {
                Input = Baseline(port, LinkPortState.NotListening),
                Expect = LinkSetupVerdict.NotListening
            });

            // 2. 只在回环上监听
            list.Add(new Case
            {
                Input = Baseline(port, LinkPortState.LoopbackOnly),
                Expect = LinkSetupVerdict.LoopbackOnly
            });

            // 3. 只监听 v4
            list.Add(new Case
            {
                Input = Baseline(port, LinkPortState.V4Only),
                Expect = LinkSetupVerdict.V4Only
            });

            // 4. 没有公网地址
            var noAddr = Baseline(port, LinkPortState.V6Ready);
            noAddr.Address = null;
            list.Add(new Case { Input = noAddr, Expect = LinkSetupVerdict.NoPublicAddress });

            // 5. NAT66
            var nat = Baseline(port, LinkPortState.V6Ready);
            nat.Nat = Ipv6NatVerdict.Nat66;
            list.Add(new Case { Input = nat, Expect = LinkSetupVerdict.Nat66 });

            // 6. 回连失败 + 防火墙开着且没放行 → 防火墙嫌疑
            var fw = Baseline(port, LinkPortState.V6Ready);
            fw.Callback = new CallbackProbeResult { Detail = "连接超时" };
            fw.Firewall = new FirewallReport
            {
                Available = true,
                CurrentProfiles = 4,
                PublicEnabled = true,
                OurRuleExists = false
            };
            list.Add(new Case { Input = fw, Expect = LinkSetupVerdict.FirewallSuspect });

            // 7. 回连失败 + 已放行 → 防火墙之外
            var beyond = Baseline(port, LinkPortState.V6Ready);
            beyond.Callback = new CallbackProbeResult { Detail = "连接超时" };
            beyond.Firewall = new FirewallReport
            {
                Available = true,
                CurrentProfiles = 4,
                PublicEnabled = true,
                OurRuleExists = true
            };
            list.Add(new Case { Input = beyond, Expect = LinkSetupVerdict.BlockedElsewhere });

            // 8. 回连成功 → 可发布
            var ready = Baseline(port, LinkPortState.V6Ready);
            ready.Callback = new CallbackProbeResult { Ok = true, RttMs = 18, Detail = "TCP 建连成功" };
            list.Add(new Case { Input = ready, Expect = LinkSetupVerdict.Ready });

            // 9. 没有回连证据 → 疑似
            var unknown = Baseline(port, LinkPortState.V6Ready);
            unknown.Callback = new CallbackProbeResult { Skipped = true, Detail = "未配置探测服务" };
            list.Add(new Case { Input = unknown, Expect = LinkSetupVerdict.Unverified });

            return list;
        }

        /// <summary>构造一个「一切正常」的基线，测试只覆盖要验证的那一个变量。</summary>
        private static LinkEntryResult Baseline(int port, LinkPortState portState)
        {
            return new LinkEntryResult
            {
                Port = port,
                Listening = new LinkPortReport { State = portState },
                Address = new Ipv6AddressInfo { Address = "240e:3b0:1:2::5", IsGlobal = true, InterfaceUp = true },
                Nat = Ipv6NatVerdict.NoTranslation,
                Firewall = new FirewallReport
                {
                    Available = true,
                    CurrentProfiles = 2,
                    PrivateEnabled = true,
                    OurRuleExists = true
                },
                Callback = new CallbackProbeResult { Skipped = true, Detail = "基线" }
            };
        }

        private static int Assert(List<string> lines, string name, LinkPortState expect, Func<LinkPortState> actual)
        {
            LinkPortState got;
            try
            {
                got = actual();
            }
            catch (Exception ex)
            {
                lines.Add($"    失败：{name} → 异常 {ex.GetType().Name}：{ex.Message}");
                return 0;
            }
            bool ok = got == expect;
            lines.Add($"    {(ok ? "通过" : "失败")}：{name} → 期望 {expect}，实际 {got}");
            return ok ? 1 : 0;
        }

        /// <summary>
        /// 找一个「已知存在」的防火墙规则名，用于验证按名字反查的命中路径。
        /// <para>
        /// <c>INetFwRules</c> 不支持数字索引，只能按名字取值，所以必须先从别处拿一个真实名字。
        /// 这里用 <c>netsh</c> 只读列出规则（只取第一行的名字），失败则返回空串让自检降级为「跳过」。
        /// </para>
        /// </summary>
        private static string KnownRuleName()
        {
            try
            {
                string netsh = Path.Combine(Environment.SystemDirectory ?? @"C:\Windows\System32", "netsh.exe");
                if (!File.Exists(netsh))
                    return "";
                var info = new System.Diagnostics.ProcessStartInfo(netsh,
                    "advfirewall firewall show rule name=all dir=in")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                using (System.Diagnostics.Process process = System.Diagnostics.Process.Start(info))
                {
                    if (process == null)
                        return "";
                    string text = process.StandardOutput.ReadToEnd();
                    process.WaitForExit(20000);
                    foreach (string line in text.Split('\n'))
                    {
                        string trimmed = line.Trim().TrimEnd('\r');
                        // 中英文两种标签都认：不同语言包下 netsh 输出不同
                        foreach (string prefix in new[] { "Rule Name:", "规则名称:" })
                        {
                            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            {
                                string name = trimmed.Substring(prefix.Length).Trim();
                                if (name.Length > 0)
                                    return name;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[SetupTest] 读取已知规则名失败");
            }
            return "";
        }

        /// <summary>绑一个临时监听，用于验证「在监听」的识别。端口 0 由系统分配。</summary>
        private static TcpListener Listen(IPAddress address)
        {
            var listener = new TcpListener(address, 0);
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
                listener.Server.DualMode = address.Equals(IPAddress.IPv6Any);
            listener.Start();
            return listener;
        }

        /// <summary>找一个确定没有进程监听的端口（从 40000 往上试）。</summary>
        private static int FindClosedPort()
        {
            for (int p = 40000; p < 40100; p++)
            {
                if (ModLinkSetup.ProbePort(p).State == LinkPortState.NotListening)
                    return p;
            }
            return 49999;
        }

        private static int ResolvePort()
        {
            string text = Environment.GetEnvironmentVariable("PCL_LINK_TEST_PORT") ?? "";
            return int.TryParse(text, out int port) && port > 0 && port <= 65535 ? port : 25565;
        }

        private static void Write(List<string> lines)
        {
            try
            {
                DirectoryUtils.Create(Paths.Base + @"PCL\");
                File.WriteAllText(Paths.Base + @"PCL\link-ipv6-setup-test.txt",
                    string.Join("\r\n", lines), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[SetupTest] 报告写入失败");
            }
            foreach (string line in lines) Logger.Info("[SetupTest] " + line);
        }
    }
}
