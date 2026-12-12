using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using MeloongCore;
using Newtonsoft.Json.Linq;

namespace PCL
{
    /// <summary>
    /// 启动器自动更新。
    ///
    /// 从 GitHub Releases API 拉取本仓库的版本列表，解析 tag 得到渠道与 VersionCode，
    /// 按用户选择的「更新渠道」与「陆续退出测试版」策略挑出目标版本，下载对应架构的
    /// 单文件 exe，生成一个等待主进程退出后覆盖并重启的批处理脚本，最后退出本进程。
    ///
    /// 设计要点（2026-12-12 版本号体系改造后）：
    /// 1. 版本名本身就是自描述的：<c>2.1010-1205</c> 里已经含大版本号、渠道位与构建号，
    ///    客户端不再需要复刻一套「周期基址 + 渠道偏移 + 序号」的号段公式，与 CI 天然同源。
    /// 2. 比较规则与用户裁决一致：先比大版本号，再比渠道位，最后比构建号；
    ///    正式版（2.1010，无后缀）只比大版本号。三者被编码进同一个整数
    ///    （<see cref="ModBuildChannel.EncodeVersionCode"/>），所以「只升不降」仍可用数值比较实现。
    /// 3. 旧 4 段标签（v2.101.0.1-dev.1）保留兼容解析：老版本的号段是 5000–5199，
    ///    整体低于新体系（1 亿量级），升级后不会被当成更新，也不会触发降级。
    /// 4. 渠道是编译期常量，进程一旦被替换，重启后的 exe 天然就是新渠道——所以晋级只要
    ///    选中目标 release 即可，生效渠道在下载完成时写回设置，防止重复提示。
    /// 5. 全流程只读 GitHub 公开 API，失败一律记日志并静默返回，绝不阻塞启动。
    /// </summary>
    public static class ModUpdate
    {
        private const string Repo = "skchuowei/pcl_next";
        private const string ApiUrl = "https://api.github.com/repos/" + Repo + "/releases?per_page=50";
        private const string ReleasesUrl = "https://github.com/" + Repo + "/releases";

        /// <summary>releases 列表的缓存时长。自动更新不需要秒级新鲜度，10 分钟足够且能省配额。</summary>
        private static readonly TimeSpan ApiTtl = TimeSpan.FromMinutes(10);

        /// <summary>单文件 exe 的下载上限（1 GB），远大于实际制品，只用来挡住异常响应。</summary>
        private const int AssetMaxBytes = 1024 * 1024 * 1024;

        /// <summary>一次 Release 的解析结果。</summary>
        public class ReleaseInfo
        {
            public string Tag;
            public string VersionName;
            public int VersionCode;
            public ModBuildChannel.Channels Channel;
            public string X64Asset;   // browser_download_url
            public string Arm64Asset;
            public string Body;       // Release 说明正文（更新日志用）
        }

        /// <summary>更新检查结果，供 UI 展示与后续下载。</summary>
        public class CheckResult
        {
            public bool HasUpdate;
            public ReleaseInfo Target;
            public bool IsPromotion;     // 是否为渠道晋级（而非同渠道小版本升级）
            public string Message;       // 面向用户的说明
        }

        #region tag 解析（新体系 2.1010-1205；旧 4 段标签兼容）

        // 新体系：v2.1010-1205 / v2.1010（正式版）/ v2.1011-1205（SP1）/ 可带 -Windows 平台后缀。
        private static readonly Regex TagRegex = new Regex(
            @"^(?:v)?(?<ver>2\.\d{4}(?:-\d{3,})?)(?:-(?<platform>Windows|Linux|Android))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // 旧体系（≤ 2026-12-11）：v2.101.0.1-dev.1，号段 5000–5199。保留解析只为兼容历史 Release。
        private static readonly Regex LegacyTagRegex = new Regex(
            @"^(?:v)?(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)\.(?<build>\d+)(?:-(?<chan>dev|slush|alpha|beta|rc|sp|snapshot)\.?(?<seq>\d+)?)?(?:-(?<platform>Windows|Linux|Android))?$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>旧体系号段偏移（dev +0 / slush +10 / alpha +20 / beta +60 / rc +90 / sp +95）。</summary>
        private static int LegacyOffsetOf(ModBuildChannel.Channels Channel)
        {
            switch (Channel)
            {
                case ModBuildChannel.Channels.Dev: return 0;
                case ModBuildChannel.Channels.Slush: return 10;
                case ModBuildChannel.Channels.Alpha: return 20;
                case ModBuildChannel.Channels.Beta: return 60;
                case ModBuildChannel.Channels.Rc: return 90;
                case ModBuildChannel.Channels.Snapshot: return 95;
                default: return 0;
            }
        }

        /// <summary>
        /// 解析一个 tag。返回 null 表示不是有效的 Windows 主阶梯版本 tag
        /// （Linux/Android 平台 tag、非版本号 tag 一律忽略）。
        /// </summary>
        public static ReleaseInfo ParseTag(string Tag)
        {
            if (string.IsNullOrEmpty(Tag))
                return null;
            string Trimmed = Tag.Trim();

            var m = TagRegex.Match(Trimmed);
            if (m.Success)
            {
                string Platform = m.Groups["platform"].Value;
                if (Platform.Equals("Linux", StringComparison.OrdinalIgnoreCase)
                    || Platform.Equals("Android", StringComparison.OrdinalIgnoreCase))
                    return null;

                ModBuildChannel.VersionParts Parts;
                string VersionName = m.Groups["ver"].Value;
                if (!ModBuildChannel.TryParseVersion(VersionName, out Parts))
                    return null;

                var Channel = ModBuildChannel.ChannelOf(Parts);
                int VersionCode = ModBuildChannel.EncodeVersionCode(
                    Parts.BaseVersion, ModBuildChannel.RankOf(Channel), Parts.Build);
                return new ReleaseInfo
                {
                    Tag = Trimmed,
                    VersionName = VersionName,
                    VersionCode = VersionCode,
                    Channel = Channel
                };
            }

            // ── 旧 4 段标签：只为让历史 Release 仍能被识别（升级后它们的号段一定更小）──
            var l = LegacyTagRegex.Match(Trimmed);
            if (!l.Success)
                return null;
            string LegacyPlatform = l.Groups["platform"].Value;
            if (LegacyPlatform.Equals("Linux", StringComparison.OrdinalIgnoreCase)
                || LegacyPlatform.Equals("Android", StringComparison.OrdinalIgnoreCase))
                return null;

            int Minor = int.Parse(l.Groups["minor"].Value);
            int Seq = l.Groups["seq"].Success ? int.Parse(l.Groups["seq"].Value) : 1;
            string ChanStr = l.Groups["chan"].Value.ToLowerInvariant();
            ModBuildChannel.Channels LegacyChannel;
            switch (ChanStr)
            {
                case "dev": LegacyChannel = ModBuildChannel.Channels.Dev; break;
                case "slush": LegacyChannel = ModBuildChannel.Channels.Slush; break;
                case "alpha": LegacyChannel = ModBuildChannel.Channels.Alpha; break;
                case "beta": LegacyChannel = ModBuildChannel.Channels.Beta; break;
                case "sp":
                case "snapshot": LegacyChannel = ModBuildChannel.Channels.Snapshot; break;
                default: LegacyChannel = ModBuildChannel.Channels.Rc; break; // 无渠道段 = 正式版
            }

            // 旧口径：VersionCode = 5000 + 100 × (次版本 - 100) + 偏移 + 序号 - 1
            const int BaseOfCycle1 = 5000; // 周期 1（2.100）的基址
            int LegacyBase = BaseOfCycle1 + 100 * (Minor - 100);
            int LegacyCode = LegacyBase + LegacyOffsetOf(LegacyChannel) + (Seq - 1);
            string LegacyVersionName = $"{l.Groups["major"].Value}.{l.Groups["minor"].Value}.{l.Groups["patch"].Value}.{l.Groups["build"].Value}";

            return new ReleaseInfo
            {
                Tag = Trimmed,
                VersionName = LegacyVersionName,
                VersionCode = LegacyCode,
                Channel = LegacyChannel
            };
        }

        #endregion

        #region 拉取与筛选

        /// <summary>从 GitHub API 拉取并解析全部可用版本，按 VersionCode 降序。</summary>
        public static List<ReleaseInfo> FetchReleases()
        {
            // 走 dev 的 GitHub 请求层：api.github.com 不镜像但会带令牌、做限流分类，
            // 并带 10 分钟缓存；失败时回退旧缓存（stale），不会因为一次抖动就判"无更新"。
            string Json = ModGitHub.GetTextCached(
                ApiUrl,
                ModGitHub.AcceptJson,
                ApiTtl,
                out _,
                maxBytes: ModGitHub.LargeMaxBytes,
                apiHeaders: true);
            var Result = new List<ReleaseInfo>();
            if (string.IsNullOrWhiteSpace(Json))
                return Result;

            var Array = JArray.Parse(Json);
            foreach (var Item in Array)
            {
                if (Item is not JObject Obj)
                    continue;
                bool Draft = (bool?)Obj["draft"] ?? false;
                if (Draft)
                    continue; // 草稿不对外，不能作为更新目标
                string Tag = (string)Obj["tag_name"];
                var Info = ParseTag(Tag);
                if (Info == null)
                    continue;

                // 挑选与当前架构匹配的附件。命名规则见 release.yml 的 pack 步骤：
                //   x64   → PCL-Next-<版本>-<代号>-<构建号>.exe
                //   arm64 → PCL-Next-<版本>-<代号>-<构建号>-arm64.exe
                var Assets = Obj["assets"] as JArray;
                if (Assets != null)
                {
                    foreach (var A in Assets)
                    {
                        string Name = (string)A["name"] ?? "";
                        string Url = (string)A["browser_download_url"] ?? "";
                        if (!Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(Url))
                            continue;
                        bool IsArm = Name.EndsWith("-arm64.exe", StringComparison.OrdinalIgnoreCase);
                        if (IsArm)
                            Info.Arm64Asset = Url;
                        else
                            Info.X64Asset = Url;
                    }
                }
                Info.Body = (string)Obj["body"] ?? "";
                Result.Add(Info);
            }
            return Result.OrderByDescending(r => r.VersionCode).ToList();
        }

        /// <summary>当前进程对应的架构所需的附件地址。</summary>
        private static string AssetFor(ReleaseInfo Info)
        {
            bool IsArm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
            return IsArm ? Info.Arm64Asset : Info.X64Asset;
        }

        /// <summary>该 release 是否提供了当前架构的附件（双 RID 缺一不可发布，这里再兜一层）。</summary>
        private static bool HasAsset(ReleaseInfo Info)
        {
            return !string.IsNullOrEmpty(AssetFor(Info));
        }

        #endregion

        #region 渠道策略

        /// <summary>把设置里保存的渠道序号转成枚举；-1 或越界表示"跟随当前编译渠道"。</summary>
        private static ModBuildChannel.Channels ResolveTargetChannel()
        {
            int Saved = Settings.Get<int>("SystemUpdateChannel"); // 默认 -1 = 跟随当前编译渠道
            if (Saved >= 0 && Saved <= (int)ModBuildChannel.Channels.Snapshot)
                return (ModBuildChannel.Channels)Saved;
            return ModBuildChannel.Channel;
        }

        /// <summary>
        /// 核心策略：从版本列表中挑出应当升级到的目标。
        ///
        /// - 只升不降：只考虑 VersionCode > 当前 的版本（挡住跨渠道切换后的"降级"）。
        /// - 渠道过滤：只考虑 Channel >= 用户选择的渠道（不接受更低渠道的更新）。
        /// - 陆续退出测试版（Graduate）：在上述候选里取渠道最高的一版，一次跳到最高；
        ///   不开启则只取所选渠道内的最新版。
        /// </summary>
        public static CheckResult Check(List<ReleaseInfo> Releases = null)
        {
            var Result = new CheckResult();
            try
            {
                if (Releases == null)
                    Releases = FetchReleases();

                var TargetChannel = ResolveTargetChannel();
                bool Graduate = Settings.Get<bool>("SystemUpdateGraduate");
                int CurrentCode = ModBase.VersionCode;

                // 候选：版本更高 + 渠道不低于所选渠道 + 有当前架构附件
                var Candidates = Releases
                    .Where(r => r.VersionCode > CurrentCode
                                && (int)r.Channel >= (int)TargetChannel
                                && HasAsset(r))
                    .ToList();
                if (Candidates.Count == 0)
                {
                    Result.Message = "当前已是所选渠道的最新版本";
                    return Result;
                }

                ReleaseInfo Pick;
                if (Graduate)
                {
                    // 一次跳到最高：先按渠道取最高，再在该渠道内取 VersionCode 最大。
                    int HighestChannel = Candidates.Max(r => (int)r.Channel);
                    Pick = Candidates
                        .Where(r => (int)r.Channel == HighestChannel)
                        .OrderByDescending(r => r.VersionCode)
                        .First();
                }
                else
                {
                    // 不晋级：只看所选渠道内的最新版。
                    var InChannel = Candidates.Where(r => r.Channel == TargetChannel).ToList();
                    if (InChannel.Count == 0)
                    {
                        Result.Message = "所选渠道暂无新版本（存在更高渠道的更新，开启「陆续退出测试版」即可升级）";
                        return Result;
                    }
                    Pick = InChannel.OrderByDescending(r => r.VersionCode).First();
                }

                Result.HasUpdate = true;
                Result.Target = Pick;
                Result.IsPromotion = Pick.Channel != ModBuildChannel.Channel;
                Result.Message = Result.IsPromotion
                    ? $"发现新版本：{Pick.VersionName}（{ModChannelName(Pick.Channel)}，由当前 {ModChannelName(ModBuildChannel.Channel)} 晋级）"
                    : $"发现新版本：{Pick.VersionName}（{ModChannelName(Pick.Channel)}）";
                Logger.Info($"自动更新检查命中：{Pick.Tag}（VersionCode {Pick.VersionCode}），晋级={Result.IsPromotion}");
            }
            catch (Exception ex)
            {
                Result.Message = "检查更新失败：" + ex.Message;
                Logger.Warn(ex, "检查更新失败");
            }
            return Result;
        }

        private static string ModChannelName(ModBuildChannel.Channels C)
        {
            switch (C)
            {
                case ModBuildChannel.Channels.Dev: return "开发版 dev";
                case ModBuildChannel.Channels.Slush: return "收敛版 slush";
                case ModBuildChannel.Channels.Alpha: return "内测版 alpha";
                case ModBuildChannel.Channels.Beta: return "公测版 beta";
                case ModBuildChannel.Channels.Rc: return "正式版 rc";
                case ModBuildChannel.Channels.Snapshot: return "快照版 sp";
                default: return C.ToString();
            }
        }

        #endregion

        #region 下载与自替换

        /// <summary>更新用的临时目录（PathTemp 下独立子目录，跨重启保留待装文件）。</summary>
        private static string UpdateDir => PathUtils.AddSlashSuffix(ModBase.PathTemp + "Update");

        /// <summary>
        /// 下载目标版本到临时目录。返回下载后的 exe 完整路径。
        /// </summary>
        public static string Download(ReleaseInfo Info)
        {
            DirectoryUtils.Create(UpdateDir);
            string Url = AssetFor(Info);
            if (string.IsNullOrEmpty(Url))
                throw new InvalidOperationException("该版本没有匹配当前架构的附件");
            string LocalPath = UpdateDir + $"pcl-next-{Info.VersionCode}.exe";
            Logger.Info($"下载更新：{Url} → {LocalPath}");
            // 附件在 github.com / objects.githubusercontent.com，可走镜像候选；边收边写盘。
            ModGitHub.GetFileAsync(Url, LocalPath, maxBytes: AssetMaxBytes).GetAwaiter().GetResult();
            return LocalPath;
        }

        /// <summary>
        /// 就地替换正在运行的 exe：先复制到同目录的 <c>.new</c>，再把运行中的 exe 改名成 <c>.old</c>，
        /// 最后把 <c>.new</c> 改名成正式文件名。
        ///
        /// 为什么这样而不是等进程退出再覆盖（2026-12-12 修复）：
        /// 实测「生成批处理 → 由批处理等 PID 退出 → 覆盖 → 重启」这条链在 Windows 上不可靠——
        /// apply.cmd 被 ShellExecute 以隐藏窗口拉起后一句都没执行就消失了，用户点「立即重启」只看到
        /// 启动器关闭、新版本没起来（%TEMP%\PCL\Update\ 里 apply.cmd 还在、exe 没被覆盖、失败日志为空）。
        /// NTFS 允许**改名正在运行的 exe**，也允许在原位置创建同名新文件，所以整个替换可以在本进程内完成，
        /// 不依赖任何外部脚本、也不依赖「进程是否真的已经退出」。
        ///
        /// 失败时保证原程序仍在原位：改名 <c>.new</c> 失败会把 <c>.old</c> 改回来。
        /// </summary>
        private static bool TryApplyInPlace(string NewExePath, string CurrentExe)
        {
            string NewTarget = CurrentExe + ".new";
            string OldTarget = CurrentExe + ".old";
            try
            {
                File.Copy(NewExePath, NewTarget, true);
                long Expect = new FileInfo(NewExePath).Length;
                long Actual = new FileInfo(NewTarget).Length;
                if (Actual != Expect)
                {
                    Logger.Error($"更新包复制后大小不一致（{Actual} != {Expect}），放弃就地替换");
                    File.Delete(NewTarget);
                    return false;
                }

                if (File.Exists(OldTarget))
                    File.Delete(OldTarget);
                File.Move(CurrentExe, OldTarget);
                try
                {
                    File.Move(NewTarget, CurrentExe);
                }
                catch
                {
                    // 回滚：宁可这次更新不生效，也不能让启动器没有可执行文件
                    File.Move(OldTarget, CurrentExe);
                    throw;
                }
                Logger.Info($"更新包已就地替换：{CurrentExe}（旧版暂存为 {Path.GetFileName(OldTarget)}，下次启动清理）");
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "就地替换更新包失败，改用自替换脚本");
                try
                {
                    if (!File.Exists(CurrentExe) && File.Exists(OldTarget))
                        File.Move(OldTarget, CurrentExe);
                }
                catch { /* 回滚失败只能记日志 */ }
                try
                {
                    if (File.Exists(NewTarget))
                        File.Delete(NewTarget);
                }
                catch { }
                return false;
            }
        }

        /// <summary>
        /// 以脱离本进程的方式启动一个 exe。
        ///
        /// 必须带 <c>--wait</c>：程序有单实例互斥锁（<c>Application.WaitingMutex</c>），
        /// 新进程通常比旧进程先起来，没有这个参数会被「已有一个实例正在运行」直接结束掉。
        /// 带上后新实例最多等 10 秒，等旧进程退出再继续启动。
        /// </summary>
        private static bool StartDetached(string ExePath)
        {
            try
            {
                ModBase.StartProcess(new System.Diagnostics.ProcessStartInfo(ExePath)
                {
                    Arguments = "--wait",
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(ExePath)
                });
                return true;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "启动新版本失败");
                return false;
            }
        }

        /// <summary>清理上一次更新留下的 <c>.old</c> / <c>.new</c>（拿不到句柄就下次再清）。</summary>
        public static void CleanupUpdateLeftovers()
        {
            try
            {
                string Current = Environment.ProcessPath;
                if (string.IsNullOrEmpty(Current))
                    return;
                foreach (string Leftover in new[] { Current + ".old", Current + ".new" })
                {
                    try
                    {
                        if (File.Exists(Leftover))
                            File.Delete(Leftover);
                    }
                    catch { /* 正在运行的那份删不掉，留着 */ }
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "清理更新残留失败");
            }
        }

        /// <summary>
        /// 安装更新并重启。
        ///
        /// 主路径：就地改名替换（见 <see cref="TryApplyInPlace"/>），成功后直接拉起新 exe，调用方随即退出。
        /// 兜底路径：目标目录不可写（例如装在 Program Files）时，退回「等进程退出再覆盖」的批处理脚本，
        /// 但改成显式调用 cmd.exe（不再让 ShellExecute 去解释 .cmd），并把每个阶段写进 update.log。
        /// </summary>
        public static void ApplyAndRestart(string NewExePath)
        {
            string CurrentExe = Environment.ProcessPath;
            Logger.Info($"开始安装更新：{NewExePath} → {CurrentExe}");

            if (TryApplyInPlace(NewExePath, CurrentExe))
            {
                if (!StartDetached(CurrentExe))
                    Logger.Error("新版本已落盘但启动失败，请手动运行：" + CurrentExe);
                return;
            }

            SpawnApplyScript(NewExePath, CurrentExe);
        }

        /// <summary>
        /// 兜底：生成批处理并显式用 cmd.exe 执行。
        ///
        /// 与旧实现的差别（2026-12-12）：
        /// · 不再用 ShellExecute 直接启动 .cmd —— 隐藏窗口下整段脚本不执行就退出，且没有任何痕迹；
        /// · 不再用 tasklist/find 判断 PID 是否退出（PID 数字可能被别的行命中），改成「copy 失败就重试」，
        ///   文件被占用本身就是最可靠的「还没退出」信号；
        /// · 不再用 timeout（无控制台时直接报错退出），改用 ping 延时；
        /// · 每一阶段写 update.log，失败时也把旧版本重新拉起来，避免用户被晾在桌面。
        /// </summary>
        private static void SpawnApplyScript(string NewExePath, string CurrentExe)
        {
            string ScriptPath = UpdateDir + "apply.cmd";
            string LogPath = UpdateDir + "update.log";
            string NewShort = PathUtils.ToShortPath(NewExePath);
            string CurShort = PathUtils.ToShortPath(CurrentExe);
            string DirShort = PathUtils.ToShortPath(Path.GetDirectoryName(CurrentExe));
            string LogShort = PathUtils.ToShortPath(LogPath);

            string Script = new StringBuilder()
                .AppendLine("@echo off")
                .AppendLine("setlocal")
                .AppendLine($"echo [%date% %time%] 更新脚本启动 >> \"{LogShort}\"")
                .AppendLine("set /a TRY=0")
                .AppendLine(":replace")
                .AppendLine($"copy /Y \"{NewShort}\" \"{CurShort}\" >NUL 2>&1")
                .AppendLine("if not errorlevel 1 goto replaced")
                .AppendLine("set /a TRY+=1")
                .AppendLine($"echo [%date% %time%] 第 %TRY% 次覆盖失败（文件仍被占用？） >> \"{LogShort}\"")
                .AppendLine("if %TRY% GEQ 60 goto failed")
                .AppendLine("ping -n 2 127.0.0.1 >NUL")
                .AppendLine("goto replace")
                .AppendLine(":replaced")
                .AppendLine($"echo [%date% %time%] 覆盖完成，正在启动 >> \"{LogShort}\"")
                .AppendLine($"start \"\" /D \"{DirShort}\" \"{CurShort}\" --wait")
                .AppendLine($"echo [%date% %time%] 已拉起新版本 >> \"{LogShort}\"")
                .AppendLine($"del \"%~f0\"")
                .AppendLine("exit /B 0")
                .AppendLine(":failed")
                .AppendLine($"echo [%date% %time%] 覆盖失败（重试 %TRY% 次），回退启动旧版本 >> \"{LogShort}\"")
                .AppendLine($"start \"\" /D \"{DirShort}\" \"{CurShort}\" --wait")
                .AppendLine("exit /B 1")
                .ToString();
            FileUtils.Write(ScriptPath, Script);
            Logger.Info($"就地替换不可用，改用脚本：{ScriptPath}（日志 {LogPath}）");

            string CmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            if (!File.Exists(CmdExe))
                CmdExe = "cmd.exe";
            try
            {
                ModBase.StartProcess(new System.Diagnostics.ProcessStartInfo(CmdExe)
                {
                    // 用 ""..."" 包一层：路径含空格时 /c 才会按整串解析
                    Arguments = $"/c \"\"{ScriptPath}\" >> \"{LogPath}\" 2>&1\"",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = UpdateDir
                });
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "启动更新脚本失败，请手动覆盖：" + NewExePath);
            }
        }

        /// <summary>
        /// 把本次晋级后的生效渠道写回设置，避免重启后重复提示同一晋级。
        /// 「陆续退出测试版」开关保持开启，让它持续把用户从 dev 逐级推到 RC；
        /// 只有到达 RC（渠道阶梯顶端）才关闭——此后没有更高渠道，留着也没意义。
        /// </summary>
        public static void MarkInstalled(ReleaseInfo Info)
        {
            Settings.Set("SystemUpdateChannel", (int)Info.Channel);
            Settings.Set("SystemUpdateLastTag", Info.Tag);
            if (Info.Channel == ModBuildChannel.Channels.Rc || Info.Channel == ModBuildChannel.Channels.Snapshot)
                Settings.Set("SystemUpdateGraduate", false);
        }

        #endregion

        #region 交互流程

        /// <summary>
        /// 完整的"检查 → 确认 → 下载 → 确认重启"流程，供启动后台与手动按钮共用。
        /// 整个过程在工作线程执行；所有弹窗经 RunInUiWait 切到 UI 线程，避免跨线程异常。
        /// </summary>
        /// <param name="Silent">静默模式（启动时用）：无更新、失败都不弹窗，只有发现更新才提示。</param>
        public static void RunInteractiveCheck(bool Silent)
        {
            ModBase.RunInNewThread(() =>
            {
                // 用户主动关闭了更新检查
                if (Settings.Get<int>("SystemSystemUpdate") == 3)
                    return;

                // 上次更新可能留下了 pcl-next.exe.old / .new：新版本已经跑起来了，旧的该清掉
                CleanupUpdateLeftovers();

                var Result = Check();
                Settings.Set("SystemUpdateLastCheck", DateTime.Now.Ticks);

                if (!Result.HasUpdate)
                {
                    if (!Silent)
                        ModBase.RunInUiWait(() => ModMain.MyMsgBox(Result.Message, "检查更新"));
                    return;
                }

                var Target = Result.Target;
                string Body = string.IsNullOrEmpty(Target.Body) ? "" : "\r\n\r\n" + Target.Body;
                string Tip = Result.Message + Body + "\r\n\r\n" + "是否现在下载并安装？";
                int Choose = ModBase.RunInUiWait(() => ModMain.MyMsgBox(
                    Tip,
                    "发现新版本",
                    "立即更新", "稍后", "打开 Release 页",
                    Button3Action: () => ModBase.OpenWebsite(ReleasesUrl)));
                if (Choose != 1)
                    return;

                // 下载（后台线程里阻塞执行，期间用 Hint 告知用户）
                string NewExe;
                try
                {
                    ModBase.RunInUiWait(() => ModMain.Hint("正在下载 " + Target.VersionName + "，请稍候……"));
                    NewExe = Download(Target);
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "下载更新失败");
                    ModBase.RunInUiWait(() => ModMain.MyMsgBox("下载更新失败：" + ex.Message, "更新失败", IsWarn: true));
                    return;
                }

                // 下载完成，确认重启（单文件无法热替换自身，必须重启进程）
                int Restart = ModBase.RunInUiWait(() => ModMain.MyMsgBox(
                    Target.VersionName + " 已下载完成。\r\n\r\n"
                    + "安装需要重启 PCL Next，请确保当前没有正在进行的下载或游戏启动任务。\r\n"
                    + "点击【立即重启】后将自动完成安装。",
                    "安装更新", "立即重启", "稍后安装"));
                if (Restart != 1)
                    return;

                MarkInstalled(Target);
                ApplyAndRestart(NewExe);
                FormMain.EndProgramForce(ModBase.ProcessReturnValues.TaskDone);
            }, "AutoUpdate Check");
        }

        #endregion
    }
}