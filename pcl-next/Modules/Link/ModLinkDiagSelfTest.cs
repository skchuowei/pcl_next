using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using MeloongCore;

namespace PCL
{

    /// <summary>
    /// 进服失败分析器自检（<c>--link-diag-test</c>，纯离线）。
    /// <para>
    /// 分析器会把结论发给房主，判错了房主就会按错的原因折腾。所以两条都要断言：
    /// 常见失败日志必须落到对应类别；「本机是否真的建连」这条判据必须能真的测到一条 loopback 连接。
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
