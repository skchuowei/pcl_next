using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using MeloongCore;

namespace PCL
{

    /// <summary>
    /// 房主解散房间通知自检（<c>--link-close-test</c>，本机回环，不联网、不起 EasyTier）。
    /// <para>
    /// 复现的就是「房主关房后客人还显示正常延迟、收不到解散通知」这条：起一个真 Scaffolding 服务 +
    /// 一个真客户端，等成员登记成功，再解散房间，验证成员的下一次请求能拿到 255 + 「房间已解散」，
    /// 而不是被直接掐断成连接错误。
    /// </para>
    /// </summary>
    public static class ModLinkCloseSelfTest
    {

        public static void Run()
        {
            List<string> lines = new List<string>();
            lines.Add("房主解散房间通知自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            bool ok = false;
            try
            {
                ok = RunCore(lines);
            }
            catch (Exception ex)
            {
                lines.Add("[!] 自检未捕获异常：" + ex);
                Logger.Warn(ex, "[LinkCloseTest] 自检异常");
            }
            finally
            {
                lines.Add(ok ? "[结论] 通过：成员能拿到「房间已解散」通知" : "[结论] 失败：成员没拿到解散通知，见上方各步");
                Write(lines);
            }
        }

        private static bool RunCore(List<string> lines)
        {
            int port = ModLinkEasyTier.FindFreePort(31000);
            bool ok = true;

            using (ModLinkScaffold.Server server = new ModLinkScaffold.Server(port, 25565, "pclnext-mc-server-30000"))
            using (ModLinkScaffold.Client client = new ModLinkScaffold.Client())
            {
                server.Start();
                lines.Add($"[1] 服务已监听 127.0.0.1:{port}，解散前客人数 {server.GuestCount}");

                client.Connect("127.0.0.1", port, "Client-SelfTest");
                // Connect 内部已发过一次 player_ping，服务端是同一线程串行处理的，这里等它落库即可
                int guests = WaitForGuests(server, 1, 1500);
                lines.Add($"[2] 成员登记后客人数 {guests}（期望 1）：{(guests == 1 ? "OK" : "FAIL")}");
                ok &= guests == 1;

                ushort mcPort = client.GetServerPort();
                lines.Add($"[3] 解散前拿到的 MC 端口 {mcPort}（期望 25565）：{(mcPort == 25565 ? "OK" : "FAIL")}");
                ok &= mcPort == 25565;

                // 模拟房主点「关闭房间」：先标记解散
                server.NotifyRoomClosed("房主已关闭房间，房间已解散");
                lines.Add($"[4] 已标记解散，客人数 {server.GuestCount}（期望 0）：{(server.GuestCount == 0 ? "OK" : "FAIL")}");
                ok &= server.GuestCount == 0;

                string notice = null;
                try
                {
                    client.GetServerPort();
                    lines.Add("[5] 解散后的请求竟然成功了（FAIL）");
                    ok = false;
                }
                catch (LinkKickedException ex)
                {
                    notice = ex.Message;
                    lines.Add($"[5] 解散后的请求被拒，通知正文「{notice}」");
                }

                bool hasWord = notice is not null && notice.Contains("房间已解散");
                bool noMarker = notice is not null && !notice.Contains(ModLinkScaffold.KickedMarker);
                lines.Add($"[6] 正文含「房间已解散」：{(hasWord ? "OK" : "FAIL")}；已剥掉 KICKED 标记：{(noMarker ? "OK" : "FAIL")}");
                ok &= hasWord && noMarker;

                // 解散后新连进来的成员也应直接收到同样的通知，而不是进到一个「已经没了」的房间
                bool rejectedNew = false;
                try
                {
                    using (ModLinkScaffold.Client late = new ModLinkScaffold.Client())
                    {
                        late.Connect("127.0.0.1", port, "Client-Late");
                        lines.Add("[7] 解散后新成员竟然握手成功（FAIL）");
                    }
                }
                catch (LinkKickedException ex)
                {
                    rejectedNew = true;
                    lines.Add($"[7] 解散后新成员被拒，通知正文「{ex.Message}」");
                }
                lines.Add($"[8] 宽限期内新连接被拒：{(rejectedNew ? "OK" : "FAIL")}");
                ok &= rejectedNew;

                try { client.Dispose(); } catch { /* 忽略 */ }
            }

            return ok;
        }

        private static int WaitForGuests(ModLinkScaffold.Server server, int expect, int timeoutMs)
        {
            int spent = 0;
            while (spent < timeoutMs)
            {
                if (server.GuestCount >= expect)
                    return server.GuestCount;
                Thread.Sleep(50);
                spent += 50;
            }
            return server.GuestCount;
        }

        private static void Write(List<string> lines)
        {
            try
            {
                Directory.CreateDirectory(Paths.Base + @"PCL\");
                File.WriteAllText(Paths.Base + @"PCL\link-close-test.txt",
                    string.Join("\r\n", lines), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[LinkCloseTest] 报告写入失败");
            }
            foreach (string line in lines)
                Logger.Info("[LinkCloseTest] " + line);
        }

    }
}
