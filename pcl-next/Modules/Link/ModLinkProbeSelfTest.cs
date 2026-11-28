using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using MeloongCore;

namespace PCL
{

    /// <summary>
    /// 局域网端口探测自检（<c>--link-probe-test</c>，纯离线、不开游戏）。
    /// <para>
    /// 探测错了会导致「房主以为发出去了、成员连不上」，所以日志解析与进程端口枚举两条路径都要断言：
    /// 前者用真实版本会出现的几种措辞，后者在本进程上真开一个监听端口再枚举回来。
    /// </para>
    /// </summary>
    public static class ModLinkProbeSelfTest
    {

        public static void Run()
        {
            List<string> lines = new List<string>();
            lines.Add("联机端口探测自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            try
            {
                RunCore(lines);
            }
            catch (Exception ex)
            {
                lines.Add("[!] 自检未捕获异常：" + ex);
                Logger.Warn(ex, "[LinkProbeTest] 自检异常");
            }
            Write(lines);
        }

        private static void RunCore(List<string> lines)
        {
            // 1) 日志措辞：不同版本 / 加载器都会出现，任一解析失败都意味着「自动识别」对该版本失效
            lines.Add($"[1] 1.19+ 措辞：{ModLinkProbe.ParseLogPort("[10:00:00] [Render thread/INFO]: Started serving on 51234")}（期望 51234）");
            lines.Add($"[2] 旧版措辞：{ModLinkProbe.ParseLogPort("[10:00:00] [Server thread/INFO]: Local game hosted on port 25565")}（期望 25565）");
            lines.Add($"[3] 模组措辞：{ModLinkProbe.ParseLogPort("[10:00:00] Opening LAN on port 50012")}（期望 50012）");
            lines.Add($"[4] 带前导文本：{ModLinkProbe.ParseLogPort("随便什么前缀 started serving on 60001 后缀")}（期望 60001）");

            // 2) 不该命中的行必须返回 0，否则会把无关端口（比如服务器状态查询）当成局域网端口
            lines.Add($"[5] 无关日志：{ModLinkProbe.ParseLogPort("[10:00:00] Started serving on nothing")}（期望 0）");
            lines.Add($"[6] 端口越界：{ModLinkProbe.ParseLogPort("Started serving on 99999")}（期望 0）");
            lines.Add($"[7] 空行：{ModLinkProbe.ParseLogPort("")}（期望 0）");
            lines.Add($"[8] 只有 IP 没有端口：{ModLinkProbe.ParseLogPort("Started serving on 127.0.0.1")}（期望 0）");

            // 3) 进程端口枚举：本进程真开一个监听端口，必须能被枚举回来
            TcpListener listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                int bound = ((IPEndPoint)listener.LocalEndpoint).Port;
                int[] ports = ModLinkProbe.ListenPortsOf(Environment.ProcessId);
                bool found = Array.IndexOf(ports, bound) >= 0;
                lines.Add($"[9] 本进程监听 {bound} 被枚举到：{found}（枚举出 {ports.Length} 个：{string.Join(",", ports)}）");
                lines.Add($"[10] 无效 PID 返回空：{ModLinkProbe.ListenPortsOf(0).Length == 0}（期望 True）");
            }
            finally
            {
                try { listener?.Stop(); } catch { /* 忽略 */ }
            }

            // 4) 状态：未 Watch 时 IsWatching 必须为 false，避免界面误显示「正在探测」
            lines.Add($"[11] 初始 IsWatching = {ModLinkProbe.IsWatching}（期望 False）");
            ModLinkProbe.Stop();
            lines.Add($"[12] Stop 后 IsWatching = {ModLinkProbe.IsWatching}（期望 False）");
        }

        private static void Write(List<string> lines)
        {
            string text = string.Join(Environment.NewLine, lines) + Environment.NewLine;
            try
            {
                FileUtils.Write(ModBase.PathTemp + "link-probe-test.txt", text);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[LinkProbeTest] 报告写入失败");
            }
        }

    }
}
