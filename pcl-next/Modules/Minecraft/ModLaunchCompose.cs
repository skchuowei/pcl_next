using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using MeloongCore;

namespace PCL
{
    /// <summary>
    /// 启动编排（Phase A）：classpath 指纹缓存、argfile 长度治理、参数来源概览。
    /// 全部行为受 SystemDebugLaunchCompose 开关控制：开关关闭时调用方完全走原有逻辑。
    /// 只读游戏文件，不移动、不删除任何内容；argfile 写入 store/tmp/launch，由下次启动覆盖重写。
    /// </summary>
    public static class ModLaunchCompose
    {
        public static bool Enabled => ModStore.DebugLaunchComposeEnabled;

        /// <summary>命令行超过该长度就改走 argfile（Windows 上限 32767，留足余量）。</summary>
        public const int ArgFileThreshold = 24000;

        /// <summary>Java 9 才开始支持 @argfile。</summary>
        public const int MinArgFileJavaVersion = 9;

        /// <summary>Java 18 起 argfile 固定按 UTF-8 读取；9–17 走系统编码。</summary>
        public const int Utf8ArgFileJavaVersion = 18;

        #region classpath 指纹缓存

        /// <summary>
        /// 返回 classpath 字符串（分号分隔的短路径）。开关开启时按内容指纹缓存到
        /// store/cache/classpath/&lt;fingerprint&gt;.txt，命中则直接读文件。
        /// 任何异常都回退到直接拼接，保证不影响启动。
        /// </summary>
        public static string GetClasspath(IEnumerable<string> paths, out string cacheFile)
        {
            cacheFile = null;
            var List = paths as IList<string> ?? paths.ToList();
            if (!Enabled)
                return JoinShort(List);
            try
            {
                string Fingerprint = ComputeClasspathFingerprint(List);
                string Root = Path.Combine(ModMinecraft.McFolderSelected, ModStore.StoreFolderName, "cache", "classpath");
                string File = Path.Combine(Root, Fingerprint + ".txt");
                cacheFile = File;
                if (System.IO.File.Exists(File))
                {
                    string Cached = System.IO.File.ReadAllText(File, Encoding.UTF8);
                    if (!string.IsNullOrEmpty(Cached))
                    {
                        Logger.Info($"[启动编排] classpath 缓存命中：{Fingerprint.Substring(0, 12)}（{List.Count} 项，{Cached.Length} 字符）");
                        return Cached;
                    }
                }
                string Result = JoinShort(List);
                Directory.CreateDirectory(Root);
                System.IO.File.WriteAllText(File, Result, new UTF8Encoding(false));
                Logger.Info($"[启动编排] classpath 缓存写入：{Fingerprint.Substring(0, 12)}（{List.Count} 项，{Result.Length} 字符）");
                return Result;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[启动编排] classpath 缓存失败，回退直接拼接");
                return JoinShort(List);
            }
        }

        private static string JoinShort(IList<string> paths)
        {
            return string.Join(";", paths.Select(PathUtils.ToShortPath));
        }

        /// <summary>
        /// 指纹 = 每个文件的完整路径 + 长度 + 最后写入时间，按顺序参与 SHA-1。
        /// 任何一个依赖文件被替换或增删，指纹都会变化，缓存自然失效。
        /// </summary>
        private static string ComputeClasspathFingerprint(IList<string> paths)
        {
            var Builder = new StringBuilder();
            foreach (string Path in paths)
            {
                Builder.Append(PathUtils.ForCompare(Path)).Append('\n');
                try
                {
                    var Info = new FileInfo(Path);
                    if (Info.Exists)
                        Builder.Append(Info.Length).Append('|').Append(Info.LastWriteTimeUtc.Ticks).Append('\n');
                    else
                        Builder.Append("missing\n");
                }
                catch
                {
                    Builder.Append("unknown\n");
                }
            }
            using (var Hash = SHA1.Create())
            {
                byte[] Bytes = Hash.ComputeHash(Encoding.UTF8.GetBytes(Builder.ToString()));
                return Convert.ToHexString(Bytes).Substring(0, 24).ToLowerInvariant();
            }
        }

        #endregion

        #region argfile 长度治理

        /// <summary>
        /// 决定最终交给 ProcessStartInfo.Arguments 的字符串。
        /// 超过阈值且 Java ≥ 9 时写入 argfile 并返回 @"...args"；否则原样返回。
        /// 含非 ASCII 且 Java &lt; 18 时保守回退（该区间 argfile 按系统编码读取，容易乱码）。
        /// </summary>
        public static string GetProcessArguments(string arguments, int javaMajorVersion)
        {
            if (!Enabled || string.IsNullOrEmpty(arguments))
                return arguments;
            if (arguments.Length <= ArgFileThreshold)
                return arguments;
            if (javaMajorVersion < MinArgFileJavaVersion)
            {
                Logger.Info($"[启动编排] 命令行 {arguments.Length} 字符，Java {javaMajorVersion} 不支持 @argfile，保持直接拼接");
                return arguments;
            }
            if (!IsAscii(arguments) && javaMajorVersion < Utf8ArgFileJavaVersion)
            {
                Logger.Warn($"[启动编排] 命令行 {arguments.Length} 字符且含非 ASCII，Java {javaMajorVersion} 的 argfile 编码不安全，保持直接拼接");
                return arguments;
            }
            try
            {
                string Root = Path.Combine(ModMinecraft.McFolderSelected, ModStore.StoreFolderName, "tmp", "launch");
                Directory.CreateDirectory(Root);
                using (var Hash = SHA1.Create())
                {
                    byte[] Bytes = Hash.ComputeHash(Encoding.UTF8.GetBytes(arguments));
                    string File = Path.Combine(Root, Convert.ToHexString(Bytes).Substring(0, 16).ToLowerInvariant() + ".args");
                    System.IO.File.WriteAllText(File, arguments, new UTF8Encoding(false));
                    Logger.Info($"[启动编排] 命令行 {arguments.Length} 字符超过阈值，改用 @argfile：{File}");
                    return "@\"" + File + "\"";
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[启动编排] 写入 argfile 失败，回退直接拼接");
                return arguments;
            }
        }

        private static bool IsAscii(string text)
        {
            foreach (char C in text)
            {
                if (C > 127)
                    return false;
            }
            return true;
        }

        #endregion

        #region 参数来源概览

        /// <summary>
        /// 按参数形态给出粗略构成，仅用于启动日志的一次性诊断输出。
        /// 精确来源（哪一层写入）需要结构化收集链，属于后续阶段。
        /// </summary>
        public static string DescribeArguments(string arguments)
        {
            if (string.IsNullOrEmpty(arguments))
                return "无参数";
            int Memory = 0, Tuning = 0, Property = 0, Agent = 0, Module = 0, Classpath = 0, Other = 0;
            foreach (string Token in arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (Token.StartsWith("-Xmx") || Token.StartsWith("-Xms") || Token.StartsWith("-Xmn")
                    || Token.StartsWith("-Xss") || Token.StartsWith("-XstartOnFirstThread"))
                    Memory++;
                else if (Token.StartsWith("-XX:"))
                    Tuning++;
                else if (Token.StartsWith("-D"))
                    Property++;
                else if (Token.StartsWith("-javaagent:") || Token.StartsWith("-agentlib:") || Token.StartsWith("-agentpath:"))
                    Agent++;
                else if (Token.StartsWith("--add-opens") || Token.StartsWith("--add-exports")
                    || Token.StartsWith("--add-modules") || Token.StartsWith("--add-reads") || Token.StartsWith("--patch-module"))
                    Module++;
                else if (Token == "-cp" || Token == "-classpath")
                    Classpath++;
                else
                    Other++;
            }
            return $"内存 {Memory} / 调优 {Tuning} / 属性 {Property} / Agent {Agent} / 模块 {Module} / 类路径 {Classpath} / 其他 {Other}";
        }

        #endregion

        #region 支持库列表复用

        private static object LibraryCacheInstance;
        private static List<ModMinecraft.McLibEntry> LibraryCacheWithMainJar;
        private static List<ModMinecraft.McLibEntry> LibraryCacheWithoutMainJar;

        /// <summary>
        /// 清空本次启动的支持库列表缓存。每次「获取启动参数」开始时调用一次，
        /// 保证跨启动不复用旧结果（游戏文件可能在两次启动之间被更新）。
        /// </summary>
        public static void ResetLibraries()
        {
            LibraryCacheInstance = null;
            LibraryCacheWithMainJar = null;
            LibraryCacheWithoutMainJar = null;
        }

        /// <summary>
        /// 取支持库列表。开关开启时，同一实例 + 同一「是否包含主 Jar」在一次启动内只真正计算一次：
        /// McLibListGet 会解析整条 inherit 链的 JSON、逐项判断规则并检查本地文件是否存在，
        /// 而「获取启动参数」到「解压 Natives」这几步会在几十毫秒内连调三次、结果必然相同。
        /// 返回的列表仅作只读使用，调用方不得修改；任何异常都回退到直接获取。
        /// </summary>
        public static List<ModMinecraft.McLibEntry> GetLibraries(bool IncludeMainJar)
        {
            if (!Enabled)
                return ModMinecraft.McLibListGet(ModMinecraft.McInstanceSelected, IncludeMainJar);
            try
            {
                object Instance = ModMinecraft.McInstanceSelected;
                if (!ReferenceEquals(Instance, LibraryCacheInstance))
                {
                    LibraryCacheInstance = Instance;
                    LibraryCacheWithMainJar = null;
                    LibraryCacheWithoutMainJar = null;
                }
                if (IncludeMainJar)
                    return LibraryCacheWithMainJar ??= ModMinecraft.McLibListGet(ModMinecraft.McInstanceSelected, true);
                return LibraryCacheWithoutMainJar ??= ModMinecraft.McLibListGet(ModMinecraft.McInstanceSelected, false);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[启动编排] 复用支持库列表失败，回退直接获取");
                return ModMinecraft.McLibListGet(ModMinecraft.McInstanceSelected, IncludeMainJar);
            }
        }

        #endregion
    }
}
