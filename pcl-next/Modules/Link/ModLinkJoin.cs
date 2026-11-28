using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using MeloongCore;

namespace PCL
{

    /// <summary>
    /// 联机自动进服：成员启动游戏时注入连接参数，并把「进没进去」「为什么没进去」回报给房主。
    /// <para>
    /// 注入走 PCL 现成的自动进服务器通道（<c>McLaunchOptions.ServerIp</c>），
    /// 1.20+ 用 <c>--quickPlayMultiplayer</c>，更老的版本用 <c>--server/--port</c>，不额外改启动器逻辑。
    /// </para>
    /// <para>
    /// 结果判定不靠日志措辞：成功看「本机游戏进程是否真的和 <c>127.0.0.1:本地端口</c> 建了 TCP 连接」；
    /// 失败才读日志，并交给 <see cref="ModLinkDiag"/> 在后台判类别。
    /// </para>
    /// </summary>
    public static class ModLinkJoin
    {

        /// <summary>自动进服后等待建连的时间上限（秒）。慢机器 + 大整合包进服本来就要等，别设太短。</summary>
        private const int TimeoutSeconds = 90;

        private static readonly object Lock = new object();
        /// <summary>本次启动已经注入过参数、还没开始守候。</summary>
        private static bool _pending;
        private static int _watchToken;

        /// <summary>失败关键字：命中任意一条就立刻判定失败，不用等到超时。</summary>
        private static readonly string[] FailureMarkers =
        {
            "Connection refused", "ConnectException", "Failed to connect", "Disconnected",
            "Internal Exception", "timed out", "Outdated client", "Outdated server",
            "Incompatible mod set", "mod rejections", "OutOfMemoryError",
            "Server closed", "Unknown host", "crash-report"
        };

        /// <summary>
        /// 启动前调用：如果当前是「已进房的成员」，把自动进服参数塞进这次启动。
        /// 返回 true 表示确实注入了，之后 <see cref="OnGameLaunched"/> 会开始守候结果。
        /// </summary>
        public static bool TryApplyAutoJoin(ModLaunch.McLaunchOptions options)
        {
            if (options is null)
                return false;
            if (!ModLinkSession.IsActive || ModLinkSession.CurrentRole != ModLinkSession.Role.Joiner)
                return false;
            if (ModLinkSession.CurrentStage != ModLinkSession.Stage.Ready)
                return false;
            if (ModLinkSession.LocalJoinPort <= 0)
                return false;
            if (ModLinkSession.GamePort <= 0)
            {
                // 房主还没开局域网：注入了也只会连到被网关拒掉的端口，不如明确告诉用户
                ModMain.Hint("房主还没开局域网，本次启动不会自动进服；等他开服后回游戏手动连接 127.0.0.1:" +
                             ModLinkSession.LocalJoinPort, ModMain.HintType.Blue);
                return false;
            }
            string address = "127.0.0.1:" + ModLinkSession.LocalJoinPort;
            if (!string.IsNullOrEmpty(options.ServerIp) && options.ServerIp != address)
                Logger.Warn($"联机：自动进服已覆盖原本的服务器地址 {options.ServerIp} → {address}");
            options.ServerIp = address;
            lock (Lock)
                _pending = true;
            ModLaunch.McLaunchLog($"联机：已注入自动进服参数（{address}，房主实例 {ModLinkSession.GameInstance}）");
            return true;
        }

        /// <summary>游戏进程刚起来时调用（<see cref="ModLaunch"/> 里挂在进程创建之后）。</summary>
        public static void OnGameLaunched(ModMinecraft.McInstance instance, Process process)
        {
            bool pending;
            lock (Lock)
            {
                pending = _pending;
                _pending = false;
            }
            if (!pending || instance is null || process is null)
                return;
            int token;
            lock (Lock)
                token = ++_watchToken;
            int pid = process.Id;
            int joinPort = ModLinkSession.LocalJoinPort;
            string instancePath = instance.PathIndie ?? "";
            string instanceName = instance.Name;
            new Thread(() => WatchJoin(process, pid, joinPort, instancePath, instanceName, token))
            {
                IsBackground = true,
                Name = "Link-JoinWatch"
            }.Start();
        }

        /// <summary>退房时作废正在进行的守候（不再回报，避免把「自己退房」报成进服失败）。</summary>
        public static void CancelWatch()
        {
            lock (Lock)
            {
                _pending = false;
                _watchToken++;
            }
        }

        private static void WatchJoin(Process process, int pid, int joinPort, string instancePath,
            string instanceName, int token)
        {
            Logger.Info($"联机：开始守候进服结果（PID {pid} → 127.0.0.1:{joinPort}）");
            string logPath = Path.Combine(instancePath, "logs", "latest.log");
            long logOffset = 0;
            StringBuilder buffer = new StringBuilder();
            try
            {
                if (File.Exists(logPath))
                    logOffset = new FileInfo(logPath).Length; // 只看这次启动之后新增的内容
            }
            catch
            {
                logOffset = 0;
            }
            DateTime deadline = DateTime.UtcNow.AddSeconds(TimeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                if (token != _watchToken)
                    return; // 退房 / 换了另一次启动，本次作废
                // 1) 成功：那条 loopback 连接在，就说明真的进服了（不看日志措辞）
                if (ModLinkProbe.HasEstablishedTo(pid, "127.0.0.1", joinPort))
                {
                    Report(instanceName, true, "", "ok", "", "");
                    return;
                }
                // 2) 进程没了：在进服前就崩溃或用户自己关了
                bool exited;
                try
                {
                    exited = process.HasExited;
                }
                catch
                {
                    exited = true;
                }
                if (exited)
                {
                    ReadNewLog(logPath, ref logOffset, buffer);
                    ReportFailure(instanceName, "游戏进程已退出（可能在进服前崩溃，或被手动关闭）", buffer.ToString());
                    return;
                }
                // 3) 日志里出现明确失败：立刻收工，不再空等到超时
                ReadNewLog(logPath, ref logOffset, buffer);
                string text = buffer.ToString();
                foreach (string marker in FailureMarkers)
                {
                    if (text.IndexOf(marker, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    ReportFailure(instanceName, "", text);
                    return;
                }
                Thread.Sleep(1500);
            }
            ReadNewLog(logPath, ref logOffset, buffer);
            ReportFailure(instanceName,
                $"等了 {TimeoutSeconds} 秒仍没和房主世界建立连接", buffer.ToString());
        }

        /// <summary>把日志新增的部分读进缓冲区（只保留尾部，避免越积越大）。</summary>
        private static void ReadNewLog(string logPath, ref long offset, StringBuilder buffer)
        {
            try
            {
                if (!File.Exists(logPath))
                    return;
                using FileStream stream = new FileStream(logPath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length < offset)
                    offset = 0; // 日志被轮转了，从头读
                if (stream.Length == offset)
                    return;
                stream.Seek(offset, SeekOrigin.Begin);
                using StreamReader reader = new StreamReader(stream, Encoding.UTF8);
                string added = reader.ReadToEnd();
                offset = stream.Position;
                buffer.Append(added);
                const int Keep = 20000;
                if (buffer.Length > Keep)
                    buffer.Remove(0, buffer.Length - Keep);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：读取游戏日志失败");
            }
        }

        /// <summary>后台分析 + 回报失败。分析器只做规则判定，不影响任何游戏流程。</summary>
        private static void ReportFailure(string instanceName, string fallbackReason, string logText)
        {
            try
            {
                ModLinkDiag.Diagnosis diagnosis = ModLinkDiag.Analyze(logText, fallbackReason);
                string evidence = ModLinkDiag.Excerpt(logText);
                Logger.Warn($"联机：进服失败（{diagnosis.Category}）：{diagnosis.Summary}");
                ModLinkSession.ReportJoinResult("failed", diagnosis.Summary, diagnosis.Category,
                    diagnosis.Suggestion, evidence);
                string hint = "进服失败：" + diagnosis.Summary;
                if (!string.IsNullOrEmpty(diagnosis.Suggestion))
                    hint += "；" + diagnosis.Suggestion;
                ModBase.RunInUi(() => ModMain.Hint(hint, ModMain.HintType.Red));
                _ = instanceName;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：回报进服失败结果时出错");
            }
        }

        private static void Report(string instanceName, bool ok, string reason, string category, string suggestion,
            string evidence)
        {
            try
            {
                if (ok)
                {
                    Logger.Info("联机：已进入房主的世界");
                    ModLinkSession.ReportJoinResult("ok", "已进入房主的世界", "ok", "", "");
                    ModBase.RunInUi(() => ModMain.Hint("已自动进入房主的世界", ModMain.HintType.Green));
                }
                else
                {
                    ModLinkSession.ReportJoinResult("failed", reason, category, suggestion, evidence);
                }
                _ = instanceName;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：回报进服结果失败");
            }
        }

    }
}
