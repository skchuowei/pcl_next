using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace PCL
{

    /// <summary>
    /// 联机进服失败的报错分析器。
    /// <para>
    /// 成员进服失败时，后台线程把「为什么连不上」判成一个固定的类别，附一句人话结论与一条可执行的建议，
    /// 然后连同日志摘录一起回报给房主。这样房主看到的不是一坨堆栈，而是「端口没开 / 超时 / mod 不匹配」这种能直接处理的结论。
    /// </para>
    /// <para>
    /// 分析器本身是进程内的独立模块（跑在后台线程里），不额外起进程；判定只用日志关键字与固定规则，
    /// 不做任何联网推断，误判时房主仍能看到原始摘录自行判断。
    /// </para>
    /// </summary>
    public static class ModLinkDiag
    {

        /// <summary>分析结论。</summary>
        public sealed class Diagnosis
        {
            /// <summary>类别代号，用于统计与去重（如 <c>port-closed</c>）。</summary>
            public string Category { get; set; } = "unknown";
            /// <summary>一句话结论，给房主直接看。</summary>
            public string Summary { get; set; } = "未知原因进服失败";
            /// <summary>处理建议。</summary>
            public string Suggestion { get; set; } = "";

            public override string ToString()
            {
                return string.IsNullOrEmpty(Suggestion) ? Summary : Summary + "；" + Suggestion;
            }
        }

        private sealed class Rule
        {
            public string Category;
            public string Summary;
            public string Suggestion;
            public Regex[] Patterns;
        }

        /// <summary>
        /// 规则表，**顺序敏感**：越具体的放越前面。
        /// 「连接被拒」必须排在「超时」之前，否则 netty 的复合异常会被归到超时里，房主看到的原因就变成误导性的。
        /// </summary>
        private static readonly Rule[] Rules = new Rule[]
        {
            new Rule
            {
                Category = "port-closed",
                Summary = "房主的游戏端口没开放，连接被拒",
                Suggestion = "让房主在游戏里点「对局域网开放」后，再回游戏重连",
                Patterns = new[]
                {
                    new Regex(@"Connection refused", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                    new Regex(@"ConnectException", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                    new Regex(@"无法连接|连接被拒绝", RegexOptions.IgnoreCase | RegexOptions.Compiled)
                }
            },
            new Rule
            {
                Category = "port-changed",
                Summary = "房主换过游戏实例，端口已变，当前那局连接的旧端口已失效",
                Suggestion = "关掉当前这一局，在游戏里重新连接 127.0.0.1 的联机端口",
                Patterns = new[]
                {
                    new Regex(@"旧端口|端口.*失效|房主换到", RegexOptions.IgnoreCase | RegexOptions.Compiled)
                }
            },
            new Rule
            {
                Category = "mod-mismatch",
                Summary = "双方 mod / 版本不一致，服务端或客户端拒绝握手",
                Suggestion = "用房主放出的联机包重装一遍实例，别在自己那份上手工加 mod",
                Patterns = new[]
                {
                    new Regex(@"Incompatible mod set|mod rejections|Missing or unsupported mandatory", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                    new Regex(@"Registry.*missing|Missing registry entries|unknown item|协议版本.*不匹配", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                    new Regex(@"mismatched mod channel|channel.*not registered", RegexOptions.IgnoreCase | RegexOptions.Compiled)
                }
            },
            new Rule
            {
                Category = "version-mismatch",
                Summary = "客户端与服务端版本不同（如 1.20.1 连 1.20.4）",
                Suggestion = "用与房主相同的实例版本（联机包里装出来的那份）启动",
                Patterns = new[]
                {
                    new Regex(@"Outdated client|Outdated server|Unknown protocol|Incompatible protocol", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                    new Regex(@"版本不匹配|This server does not support", RegexOptions.IgnoreCase | RegexOptions.Compiled)
                }
            },
            new Rule
            {
                Category = "auth",
                Summary = "账号验证没过（离线/正版登录态失效）",
                Suggestion = "重新登录账号；房主开的是正版服时，成员也必须用正版账号",
                Patterns = new[]
                {
                    new Regex(@"Failed to verify username|Invalid session|Authentication servers", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                    new Regex(@"Multiplayer is disabled|未验证|登录失效", RegexOptions.IgnoreCase | RegexOptions.Compiled)
                }
            },
            new Rule
            {
                Category = "memory",
                Summary = "游戏内存不足，进服时被服务端世界数据压崩",
                Suggestion = "调大内存分配（建议 4G 以上），关掉多余的光影/材质包再试",
                Patterns = new[]
                {
                    new Regex(@"OutOfMemoryError|Java heap space|GC overhead limit", RegexOptions.IgnoreCase | RegexOptions.Compiled)
                }
            },
            new Rule
            {
                Category = "server-closed",
                Summary = "服务端把连接关掉了（房主退出了世界或关闭了局域网）",
                Suggestion = "等房主重新开一局，再回游戏重连",
                Patterns = new[]
                {
                    new Regex(@"Server closed|server closed the connection|Disconnected", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                    new Regex(@"房主已关服", RegexOptions.IgnoreCase | RegexOptions.Compiled)
                }
            },
            new Rule
            {
                Category = "timeout",
                Summary = "连接超时（多半是中继不通或防火墙拦了）",
                Suggestion = "让房主重开一次房间；仍不行就换 EasyTier 节点或关掉本机防火墙的拦截",
                Patterns = new[]
                {
                    new Regex(@"timed out|Read timed out|TimeoutException|SocketTimeout", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                    new Regex(@"连接超时|握手超时", RegexOptions.IgnoreCase | RegexOptions.Compiled)
                }
            },
            new Rule
            {
                Category = "crash",
                Summary = "游戏在进服过程中崩溃了",
                Suggestion = "看实例 logs 下的 crash-report；多半是 mod 组合问题，用联机包里的原样实例复测",
                Patterns = new[]
                {
                    new Regex(@"crash-report|Exception in thread ""Render thread""|A fatal error has been detected", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                    new Regex(@"游戏崩溃|crash", RegexOptions.IgnoreCase | RegexOptions.Compiled)
                }
            }
        };

        /// <summary>
        /// 分析一段日志（通常只喂进服前后那几十行）加上已知原因，给出结论。
        /// </summary>
        /// <param name="logText">日志摘录，可为空。</param>
        /// <param name="fallbackReason">调用方已知的失败原因（如「游戏进程已退出」），日志判不出来时用它。</param>
        public static Diagnosis Analyze(string logText, string fallbackReason = "")
        {
            Diagnosis diagnosis = new Diagnosis();
            string text = logText ?? "";
            foreach (Rule rule in Rules)
            {
                foreach (Regex pattern in rule.Patterns)
                {
                    Match match = pattern.Match(text);
                    if (!match.Success)
                        continue;
                    diagnosis.Category = rule.Category;
                    diagnosis.Summary = rule.Summary;
                    diagnosis.Suggestion = rule.Suggestion;
                    return diagnosis;
                }
            }
            // 规则都没命中：把调用方给的原因原样端出去，但打上 unknown，方便以后按类别补规则
            diagnosis.Category = "unknown";
            if (!string.IsNullOrWhiteSpace(fallbackReason))
                diagnosis.Summary = fallbackReason.Trim();
            else
                diagnosis.Summary = "进服失败，日志里没有可识别的错误";
            diagnosis.Suggestion = "把实例 logs 下的 latest.log 发给房主一起看";
            return diagnosis;
        }

        /// <summary>从整段日志里裁出进服相关的那一段（默认最后 <paramref name="lines"/> 行）。</summary>
        public static string Excerpt(string logText, int lines = 40, int maxChars = 2500)
        {
            if (string.IsNullOrEmpty(logText))
                return "";
            string[] all = logText.Replace("\r\n", "\n").Split('\n');
            int start = Math.Max(0, all.Length - lines);
            List<string> picked = new List<string>();
            for (int i = start; i < all.Length; i++)
            {
                if (all[i].Length == 0)
                    continue;
                picked.Add(all[i]);
            }
            string joined = string.Join("\n", picked);
            if (joined.Length > maxChars)
                joined = joined.Substring(joined.Length - maxChars);
            return joined;
        }

    }
}
