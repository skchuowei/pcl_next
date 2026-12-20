using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using MeloongCore;

namespace PCL
{

    /// <summary>
    /// 联机进服分析 / 启动参数自检（<c>--link-diag-test</c>，纯离线）。
    /// <para>
    /// 分析器会把结论发给房主，判错了房主就会按错的原因折腾。所以两条都要断言：
    /// 常见失败日志必须落到对应类别；「本机是否真的建连」这条判据必须能真的测到一条 loopback 连接。
    /// </para>
    /// <para>
    /// 末段顺带回归启动参数（<see cref="ModLinkSession.BuildBaseArguments"/>）与链路摘要：
    /// 数据面三件套必须所有大厅都有；「取消打洞」必须是 EasyTier 认识的 --disable-sym-hole-punching，
    /// 曾拼成 --disable-sys-hole-punching 导致 easytier-core 退出码 2、联机模块起不来。
    /// </para>
    /// </summary>
    public static class ModLinkDiagSelfTest
    {

        public static void Run()
        {
            List<string> lines = new List<string>();
            lines.Add("联机进服分析自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            try
            {
                RunCore(lines);
            }
            catch (Exception ex)
            {
                lines.Add("[!] 自检未捕获异常：" + ex);
                Logger.Warn(ex, "[LinkDiagTest] 自检异常");
            }
            Write(lines);
        }

        private static string Category(string log, string fallback = "")
        {
            return ModLinkDiag.Analyze(log, fallback).Category;
        }

        private static void RunCore(List<string> lines)
        {
            // 1) 常见失败原因 -> 固定类别（顺序敏感：「连接被拒」不能被归成「超时」）
            lines.Add($"[1] 连接被拒：{Category("java.net.ConnectException: Connection refused: no further information")}（期望 port-closed）");
            lines.Add($"[2] netty 包装的连接被拒：{Category("io.netty.channel.AbstractChannel$AnnotatedConnectException: Connection refused")}（期望 port-closed）");
            lines.Add($"[3] 超时：{Category("java.net.SocketTimeoutException: Read timed out")}（期望 timeout）");
            lines.Add($"[4] mod 不匹配：{Category("Incompatible mod set! Missing or unsupported mandatory dependencies")}（期望 mod-mismatch）");
            lines.Add($"[5] 版本不匹配：{Category("Outdated client! Please use 1.20.4")}（期望 version-mismatch）");
            lines.Add($"[6] 内存不足：{Category("java.lang.OutOfMemoryError: Java heap space")}（期望 memory）");
            lines.Add($"[7] 服务端关闭：{Category("Server closed the connection")}（期望 server-closed）");
            lines.Add($"[8] 崩溃：{Category("A fatal error has been detected by the Java Runtime Environment")}（期望 crash）");
            lines.Add($"[9] 账号验证失败：{Category("Failed to verify username! Invalid session")}（期望 auth）");

            // 2) 判不出来时要保住调用方给的原因，别把信息吞掉
            ModLinkDiag.Diagnosis unknown = ModLinkDiag.Analyze("一些无关的输出\n没有错误", "游戏进程已退出");
            lines.Add($"[10] 未知日志 + 已知原因：{unknown.Category} / {unknown.Summary}（期望 unknown / 游戏进程已退出）");

            // 3) 摘录：只留尾部、超长要截断（不然回报给房主的正文会过大）
            string big = string.Join("\n", new string('x', 200).Split('\n')) + "\nTAIL-LINE";
            ModLinkDiag.Diagnosis tailDiag = ModLinkDiag.Analyze(big);
            string excerpt = ModLinkDiag.Excerpt(big, 10, 300);
            lines.Add($"[11] 摘录保留尾部：{excerpt.EndsWith("TAIL-LINE")}，长度 {excerpt.Length} ≤ 300：{excerpt.Length <= 300}（期望 True/True）");
            lines.Add($"[12] 空日志不炸：{ModLinkDiag.Excerpt("").Length == 0}（期望 True）；未知类别兜底：{tailDiag.Category}（期望 unknown）");

            // 4) 成功判据：本进程真开一条 loopback 连接，必须能被「已建立连接」枚举测到
            TcpListener listener = null;
            TcpClient client = null;
            TcpClient accepted = null;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                int bound = ((IPEndPoint)listener.LocalEndpoint).Port;
                client = new TcpClient();
                client.Connect(IPAddress.Loopback, bound);
                accepted = listener.AcceptTcpClient();
                bool detected = ModLinkProbe.HasEstablishedTo(Environment.ProcessId, "127.0.0.1", bound);
                lines.Add($"[13] 本进程与 127.0.0.1:{bound} 建连被识别：{detected}（期望 True）");
                // 不要用「bound+1 这个端口」当反例：accept 出来的那条服务端行，远端端口正是客户端的临时端口，
                // 常常就是 bound+1，会假阳性。换地址做反例最干净。
                lines.Add($"[14] 换个地址不被识别：{ModLinkProbe.HasEstablishedTo(Environment.ProcessId, "127.0.0.2", bound)}（期望 False）");
                lines.Add($"[15] 无效 PID 返回 False：{ModLinkProbe.HasEstablishedTo(0, "127.0.0.1", bound)}（期望 False）");
            }
            finally
            {
                try { accepted?.Close(); } catch { /* 忽略 */ }
                try { client?.Close(); } catch { /* 忽略 */ }
                try { listener?.Stop(); } catch { /* 忽略 */ }
            }

            RunArgumentChecks(lines);
        }

        /// <summary>
        /// 启动参数与链路摘要回归（离线，不落盘改设置）：临时改内存缓存里的设置值，跑完还原。
        /// </summary>
        private static void RunArgumentChecks(List<string> lines)
        {
            lines.Add("[16] 联机启动参数与链路摘要（离线）：");
            // 1) 四种大厅 × 取消打洞：三件套都要有，打洞开关必须是正确拼写的 --disable-sym-hole-punching
            foreach (LobbyKind kind in new[] { LobbyKind.PclNext, LobbyKind.PclCe, LobbyKind.Terracotta, LobbyKind.PclCeScaffold })
            {
                bool compat = kind != LobbyKind.PclNext && kind != LobbyKind.PclCe;
                List<string> args = BuildArgsForTest(kind, compat, punch: false, latencyMode: 1, protocolPreference: 1);
                bool ok = args.Contains("--multi-thread")
                          && args.Contains("--enable-kcp-proxy")
                          && args.Contains("--enable-quic-proxy")
                          && args.Contains("--disable-sym-hole-punching")
                          && !args.Contains("--disable-sys-hole-punching");
                if (kind == LobbyKind.PclCeScaffold)
                    ok &= args.Contains("--p2p-only") && !args.Contains("--use-smoltcp");
                if (kind == LobbyKind.Terracotta)
                    ok &= args.Contains("--use-smoltcp");
                lines.Add($"    [{(ok ? "通过" : "失败")}] {kind}（punch=false）：三件套 + --disable-sym-hole-punching"
                          + (ok ? "" : " ← " + string.Join(" ", args)));
            }

            // 2) 勾选打洞：两个禁用参数都不能出现
            List<string> punchOn = BuildArgsForTest(LobbyKind.PclNext, false, punch: true, latencyMode: 1, protocolPreference: 1);
            bool punchOk = !punchOn.Contains("--disable-sym-hole-punching") && !punchOn.Contains("--disable-sys-hole-punching");
            lines.Add($"    [{(punchOk ? "通过" : "失败")}] PclNext（punch=true）：不带任何禁用打洞参数");

            // 3) 协议偏好 / 延迟优先开关映射
            List<string> tcpArgs = BuildArgsForTest(LobbyKind.PclNext, false, punch: true, latencyMode: 0, protocolPreference: 0);
            List<string> udpArgs = BuildArgsForTest(LobbyKind.PclNext, false, punch: true, latencyMode: 1, protocolPreference: 1);
            string ProtoOf(List<string> a)
            {
                int i = a.IndexOf("--default-protocol");
                return i >= 0 && i + 1 < a.Count ? a[i + 1] : "";
            }
            bool mapOk = ProtoOf(tcpArgs) == "tcp" && !tcpArgs.Contains("--latency-first")
                         && ProtoOf(udpArgs) == "udp" && udpArgs.Contains("--latency-first");
            lines.Add($"    [{(mapOk ? "通过" : "失败")}] 设置映射：0/0 → {ProtoOf(tcpArgs)}，1/1 → {ProtoOf(udpArgs)} + latency-first");

            // 4) 默认值：从未改过该项的用户新建大厅即走 UDP + 延迟优先
            bool defaultsOk = Equals(Settings.Entries["LinkProtocolPreference"].DefaultValue, 1)
                              && Equals(Settings.Entries["LinkLatencyMode"].DefaultValue, 1);
            lines.Add($"    [{(defaultsOk ? "通过" : "失败")}] 默认值：协议偏好="
                      + $"{Settings.Entries["LinkProtocolPreference"].DefaultValue}，延迟优先="
                      + $"{Settings.Entries["LinkLatencyMode"].DefaultValue}（期望 1 / 1）");

            // 5) 链路摘要：cost 归类（p2p → 直连、relay(n) → 中继）
            List<ModLinkEasyTier.PeerNode> hostNodes = new List<ModLinkEasyTier.PeerNode>
            {
                new ModLinkEasyTier.PeerNode { Ip = "10.114.114.114", Cost = "Local", IsLocal = true },
                new ModLinkEasyTier.PeerNode { Ip = "10.114.114.1", Hostname = "a", Cost = "p2p" },
                new ModLinkEasyTier.PeerNode { Ip = "10.114.114.2", Hostname = "b", Cost = "relay(2)" }
            };
            string hostSummary = ModLinkSession.SummarizeHostPath(hostNodes);
            string noPeerSummary = ModLinkSession.SummarizeHostPath(new List<ModLinkEasyTier.PeerNode>());
            lines.Add($"    [{(hostSummary == "直连 1 · 中继 1" ? "通过" : "失败")}] 房主侧摘要：「{hostSummary}」（期望 直连 1 · 中继 1）；空表：「{noPeerSummary}」");
            string hostName = ModLinkScaffold.PclNextHostnamePrefix + "40000";
            string joinerRelay = ModLinkSession.SummarizeJoinerPath(new List<ModLinkEasyTier.PeerNode>
            {
                new ModLinkEasyTier.PeerNode { Ip = "10.114.114.9", Hostname = "other", Cost = "p2p" },
                new ModLinkEasyTier.PeerNode { Ip = "10.114.114.114", Hostname = hostName, Cost = "relay(3)" }
            });
            string joinerDirect = ModLinkSession.SummarizeJoinerPath(new List<ModLinkEasyTier.PeerNode>
            {
                new ModLinkEasyTier.PeerNode { Ip = "10.114.114.114", Hostname = hostName, Cost = "p2p" }
            });
            bool joinerOk = joinerRelay == "中继" && joinerDirect == "直连";
            lines.Add($"    [{(joinerOk ? "通过" : "失败")}] 加入侧摘要：relay(3) → 「{joinerRelay}」，p2p → 「{joinerDirect}」（期望 中继 / 直连）");
        }

        /// <summary>用临时的内存设置值构造一次启动参数（不写注册表，跑完还原缓存）。</summary>
        private static List<string> BuildArgsForTest(LobbyKind kind, bool compat, bool punch, int latencyMode, int protocolPreference)
        {
            Settings.Setting punchEntry = Settings.Entries["LinkTryPunchSym"];
            Settings.Setting latencyEntry = Settings.Entries["LinkLatencyMode"];
            Settings.Setting protocolEntry = Settings.Entries["LinkProtocolPreference"];
            object oldPunch = punchEntry.GetCache(null) ?? Settings.Get("LinkTryPunchSym");
            object oldLatency = latencyEntry.GetCache(null) ?? Settings.Get("LinkLatencyMode");
            object oldProtocol = protocolEntry.GetCache(null) ?? Settings.Get("LinkProtocolPreference");
            punchEntry.Set(punch, null);
            latencyEntry.Set(latencyMode, null);
            protocolEntry.Set(protocolPreference, null);
            try
            {
                LobbyTarget target = new LobbyTarget
                {
                    Kind = kind,
                    FullNetworkName = "pclnext-selftest",
                    NetworkSecret = "selftest",
                    OverlayIp = "10.114.114.114",
                    CompatFlags = compat
                };
                return ModLinkSession.BuildBaseArguments(target, 40002, 40003);
            }
            finally
            {
                punchEntry.Set(oldPunch, null);
                latencyEntry.Set(oldLatency, null);
                protocolEntry.Set(oldProtocol, null);
            }
        }

        private static void Write(List<string> lines)
        {
            string text = string.Join(Environment.NewLine, lines) + Environment.NewLine;
            try
            {
                FileUtils.Write(ModBase.PathTemp + "link-diag-test.txt", text);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[LinkDiagTest] 报告写入失败");
            }
        }

    }
}
