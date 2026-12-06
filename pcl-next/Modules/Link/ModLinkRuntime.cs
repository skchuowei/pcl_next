using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using MeloongCore;

namespace PCL
{

    /// <summary>
    /// 联机「游戏槽位」：记录**实际启动的那个游戏**（不是版本选择页里选中的那一个），
    /// 并在房主侧把探测到的端口、资源清单、联机导入包串起来。
    /// <para>
    /// 与 <see cref="ModLinkSession"/> 的分工：Session 管大厅（网络 / 协议 / 网关，长生命周期），
    /// 本类管游戏（进程 / 端口 / 文件，随进程生灭）。换游戏时只换本类的内容，房间不动。
    /// </para>
    /// </summary>
    public static class ModLinkRuntime
    {

        #region 状态

        /// <summary>当前是否有游戏在运行。</summary>
        public static bool HasGame => _pid > 0;

        /// <summary>实际启动的实例名。</summary>
        public static string InstanceName { get; private set; } = "";
        /// <summary>实际启动实例的内容目录（PathIndie）。</summary>
        public static string InstancePath { get; private set; } = "";
        /// <summary>版本文案（人读）。</summary>
        public static string VersionText { get; private set; } = "";
        /// <summary>游戏进程 PID。</summary>
        public static int Pid { get; private set; }
        /// <summary>探测到的局域网端口；0 表示还没开服。</summary>
        public static int LanPort { get; private set; }
        /// <summary>端口来源（日志 / 进程端口 / 手动）。</summary>
        public static string PortSource { get; private set; } = "";

        /// <summary>资源清单落盘路径（房主侧）。</summary>
        public static string ManifestPath { get; private set; } = "";
        /// <summary>资源清单里的文件数；0 表示还没扫完。</summary>
        public static int ManifestFiles { get; private set; }

        /// <summary>联机导入包路径（房主侧，生成后先不对外分发）。</summary>
        public static string PackagePath { get; private set; } = "";
        /// <summary>联机导入包状态文案。</summary>
        public static string PackageState { get; private set; } = "";

        /// <summary>更新联机包状态，并把同一句话发给成员（成员那边下载失败时能看到房主卡在哪一步）。</summary>
        private static void SetPackageState(string state)
        {
            PackageState = state;
            if (ModLinkSession.IsHost)
                ModLinkSession.PublishHostPackState(state);
        }

        /// <summary>
        /// 房主侧探测到、但还没确认开放的端口；0 表示没有待确认端口。
        /// 探测到端口时先弹窗问「是否立即向成员开放」，确认后才真正发布给成员。
        /// </summary>
        public static int PendingPort { get; private set; }
        /// <summary>待确认端口的来源文案。</summary>
        public static string PendingSource { get; private set; } = "";

        /// <summary>已经问过是否开放的端口，避免同一个端口反复弹窗。</summary>
        private static readonly HashSet<int> AskedPorts = new HashSet<int>();

        /// <summary>状态变化通知（已切回 UI 线程）。</summary>
        public static event Action Changed;

        private static int _pid;
        private static ModMinecraft.McInstance _instance;
        private static bool _packaging;
        /// <summary>本次游戏进程是否已经补挂过「端口探测 + 联机包生成」（建房时游戏已经在跑的情况）。</summary>
        private static bool _autoPackRequested;
        /// <summary>是否正在扫描实例文件（防止清单还没写出来时被重复触发）。</summary>
        private static bool _recording;
        /// <summary>已经放出给成员的联机包路径（避免大厅每轮刷新重复起直传服务）。</summary>
        private static string _publishedPath = "";
        private static readonly HashSet<string> PackagedInstances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        #endregion

        #region 目录

        /// <summary>联机实例根目录（唯一专门联机游戏文件夹），成员下载的实例默认落这里。</summary>
        public static string InstancesRoot => ModBase.PathTemp + @"Link\Instances\";

        /// <summary>当前房间的暂存目录（清单 / 包信息）。</summary>
        public static string RoomFolder
        {
            get
            {
                string room = ModLinkSession.RoomNumber;
                if (string.IsNullOrWhiteSpace(room))
                    room = "local";
                return ModBase.PathTemp + @"Link\Rooms\" + room + @"\";
            }
        }

        #endregion

        #region 生命周期

        /// <summary>
        /// 游戏进程刚启动成功时调用（<see cref="ModLaunch"/> 里挂在「McLaunchProcess = GameProcess」之后）。
        /// </summary>
        public static void OnGameLaunched(ModMinecraft.McInstance instance, Process process)
        {
            if (instance is null || process is null)
                return;
            ModLinkProbe.Stop();
            _pid = process.Id;
            Pid = _pid;
            _instance = instance;
            InstanceName = instance.Name;
            InstancePath = instance.PathIndie ?? "";
            VersionText = SafeVersionText(instance);
            LanPort = 0;
            PortSource = "";
            PendingPort = 0;
            PendingSource = "";
            AskedPorts.Clear();
            // 启动前已经打好包（PackBeforeLaunch）：不要在这里清掉，否则等于白打一次
            bool prebuilt = !string.IsNullOrEmpty(PackagePath) && File.Exists(PackagePath)
                && InstanceName.Equals(instance.Name, StringComparison.OrdinalIgnoreCase);
            if (!prebuilt)
            {
                ManifestPath = "";
                ManifestFiles = 0;
                PackagePath = "";
                PackageState = "";
            }
            Logger.Info($"联机：记录实际启动实例 {InstanceName}（{VersionText}，PID {_pid}）");
            StartExitWatch(process);
            if (ModLinkSession.IsHost)
            {
                StartWatchPort();
                if (prebuilt)
                {
                    SetPackageState("已生成（未分发），进入大厅后自动放出");
                    Logger.Info($"联机：本次启动使用启动前已生成的联机包 {Path.GetFileName(PackagePath)}");
                }
                // 联机设置：关掉自动打包后只记录清单，房主可以在大厅里手动「生成并分发」
                else if (Settings.Get<bool>("LinkAutoPack"))
                {
                    StartRecordFiles();
                }
                else
                {
                    SetPackageState("未自动生成（可在联机大厅里手动生成）");
                    Logger.Info("联机：已关闭自动生成联机包，等待房主手动生成");
                }
            }
            RaiseChanged();
        }

        /// <summary>游戏进程退出时调用；房主侧同时撤销已发布的端口。</summary>
        public static void OnGameExited(int pid)
        {
            if (pid != _pid)
                return;
            ModLinkProbe.Stop();
            Logger.Info("联机：游戏进程已退出");
            _pid = 0;
            Pid = 0;
            _instance = null;
            LanPort = 0;
            PortSource = "";
            PendingPort = 0;
            PendingSource = "";
            AskedPorts.Clear();
            _autoPackRequested = false;
            if (ModLinkSession.IsHost)
                ModLinkSession.ClearGamePort();
            RaiseChanged();
        }

        /// <summary>手动指定端口（自动探测失败时的兜底）；填了就是明确要用，房主立即发布给成员。</summary>
        public static void SetManualPort(int port)
        {
            if (port <= 0 || port > 65535)
                return;
            AskedPorts.Add(port);
            PublishPort(port, ModLinkProbe.SourceManual);
        }

        /// <summary>把待确认端口开放给成员（大厅里「立即开放」按钮 / 弹窗确认都走这里）。</summary>
        public static void ConfirmPendingPort()
        {
            int port = PendingPort;
            if (port <= 0)
                return;
            PublishPort(port, PendingSource);
        }

        /// <summary>放弃这次开放（端口继续挂起，可在联机大厅里再开）。</summary>
        public static void DeclinePendingPort()
        {
            if (PendingPort <= 0)
                return;
            Logger.Info($"联机：已暂不开放端口 {PendingPort}（可在联机大厅里重新开放）");
            RaiseChanged();
        }

        /// <summary>
        /// 探测回调：房主侧不直接发布，先挂起并弹窗询问；用户确认后才 <see cref="ModLinkSession.PublishGamePort"/>。
        /// 同一个端口只问一次（拒绝后不会每秒重复弹）。
        /// </summary>
        private static void ApplyPort(int port, string source)
        {
            if (port <= 0 || port > 65535)
                return;
            if (!ModLinkSession.IsHost)
            {
                // 加入侧自己的游戏也可能开局域网，只记录，不对外发布
                LanPort = port;
                PortSource = source;
                RaiseChanged();
                return;
            }
            if (!AskedPorts.Add(port))
            {
                PendingPort = port;
                PendingSource = source;
                RaiseChanged();
                return;
            }
            PendingPort = port;
            PendingSource = source;
            // 联机设置：勾了「探测到端口后自动开放」就不再弹窗，探测到即发布
            if (Settings.Get<bool>("LinkAutoOpenPort"))
            {
                AskedPorts.Add(port);
                Logger.Info($"联机：探测到端口 {port}（{source}），按设置自动向成员开放");
                PublishPort(port, source);
                return;
            }
            Logger.Info($"联机：探测到端口 {port}（{source}），等待房主确认是否向成员开放");
            RaiseChanged();
            AskOpenPort(port, source);
        }

        /// <summary>真正发布端口给成员（房主侧）。</summary>
        private static void PublishPort(int port, string source)
        {
            LanPort = port;
            PortSource = source;
            PendingPort = 0;
            PendingSource = "";
            if (ModLinkSession.IsHost)
                ModLinkSession.PublishGamePort(port, source, InstanceName, VersionText);
            RaiseChanged();
        }

        /// <summary>弹窗询问房主：是否立即把刚探测到的端口开放给大厅成员。</summary>
        private static void AskOpenPort(int port, string source)
        {
            ModBase.RunInUi(() =>
            {
                try
                {
                    int result = ModMain.MyMsgBox(
                        "检测到你的游戏已经在局域网开放（端口 " + port + "，来源：" + source + "）。\n" +
                        "是否立即向大厅成员开放这个端口？\n\n" +
                        "选「稍后再说」的话，成员暂时连不上；之后可以在联机大厅里点「立即开放」补开。",
                        "开放联机端口", Button1: "立即开放", Button2: "稍后再说", Button3: "关闭");
                    if (result == 1)
                    {
                        ConfirmPendingPort();
                        ModMain.Hint("联机端口 " + port + " 已向成员开放", ModMain.HintType.Green);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "联机：弹窗询问开放端口失败");
                }
            });
        }

        private static void StartWatchPort()
        {
            if (string.IsNullOrEmpty(InstancePath))
                return;
            // 只排除联机自己的端口；目标进程是 MC，它名下的监听端口基本就是开局域网的端口
            ModLinkProbe.Watch(InstancePath, _pid, new[] { ModLinkTransfer.DefaultPort }, ApplyPort);
        }

        /// <summary>
        /// 房主建房时游戏已经在跑（尤其是互通大厅：必须先开局域网、再填端口建房）：
        /// <see cref="OnGameLaunched"/> 早就过去了，端口探测与联机包生成都没人触发，
        /// 这里补挂一次，否则成员会一直看到「房主还没有放出联机包」。
        /// 每个游戏进程只补一次。
        /// </summary>
        public static void EnsureHostReadyForRunningGame()
        {
            if (_autoPackRequested || !ModLinkSession.IsHost || !HasGame || _pid <= 0)
                return;
            if (string.IsNullOrEmpty(InstancePath) || !Directory.Exists(InstancePath))
                return;
            if (_recording || _packaging || !string.IsNullOrEmpty(ManifestPath) || !string.IsNullOrEmpty(PackagePath))
            {
                // 已经有一轮扫描 / 打包在跑（游戏本来就是在大厅里启动的），不用再来一遍
                _autoPackRequested = true;
                return;
            }
            _autoPackRequested = true;
            Logger.Info("联机：建房时游戏已在运行，补挂端口探测与联机包生成");
            new Thread(() =>
            {
                try
                {
                    // 游戏在开始盯梢之前就开了局域网：一次性把端口捞回来，别等日志里下一次开服
                    if (LanPort <= 0)
                    {
                        int port = ModLinkProbe.DetectNow(InstancePath, _pid,
                            new[] { ModLinkTransfer.DefaultPort }, out string source);
                        if (port > 0)
                            ApplyPort(port, source);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "联机：补探测游戏端口失败");
                }
                try
                {
                    StartWatchPort();
                    if (Settings.Get<bool>("LinkAutoPack"))
                    {
                        StartRecordFiles();
                    }
                    else
                    {
                        SetPackageState("未自动生成（可在联机大厅里手动生成）");
                        RaiseChanged();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "联机：补生成联机包失败");
                    SetPackageState("生成失败：" + ex.Message);
                    RaiseChanged();
                }
            })
            { IsBackground = true }.Start();
        }

        private static string SafeVersionText(ModMinecraft.McInstance instance)
        {
            try
            {
                return instance.VersionDisplayName();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：取版本文案失败");
                return instance.Name;
            }
        }

        private static void StartExitWatch(Process process)
        {
            int pid = process.Id;
            new Thread(() =>
            {
                try
                {
                    process.WaitForExit();
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "联机：等待游戏进程退出失败");
                }
                try { OnGameExited(pid); } catch (Exception ex) { Logger.Warn(ex, "联机：处理游戏退出失败"); }
            })
            { IsBackground = true }.Start();
        }

        #endregion

        #region 启动前打包（同步，打包完再继续启动）

        /// <summary>
        /// 点击「启动游戏」时、进程还没起来的阶段先把联机包打好：
        /// 此时 world 的 session.lock、日志文件都还没被 MC 打开，不会再撞共享冲突；
        /// 打完只是落盘，等进了大厅（<see cref="ModLinkSession.Stage.Ready"/>）再由
        /// <see cref="TryPublishPrebuiltPackage"/> 放给成员。
        /// 只对房主且开了自动打包的实例生效；失败不阻断启动，只提示。
        /// </summary>
        public static void PackBeforeLaunch(ModMinecraft.McInstance instance)
        {
            if (instance is null || !ModLinkSession.IsHost)
                return;
            if (!Settings.Get<bool>("LinkAutoPack"))
            {
                Logger.Info("联机：已关闭自动生成联机包，启动前不打包");
                return;
            }
            string instancePath = instance.PathIndie ?? "";
            if (string.IsNullOrEmpty(instancePath) || !Directory.Exists(instancePath))
                return;
            if (!string.IsNullOrEmpty(PackagePath) && File.Exists(PackagePath)
                && InstanceName.Equals(instance.Name, StringComparison.OrdinalIgnoreCase))
                return;
            Logger.Info($"联机：启动前生成联机包（实例 {instance.Name}）");
            SetPackageState("正在生成联机包（启动前）…");
            RaiseChanged();
            try
            {
                InstanceName = instance.Name;
                InstancePath = instancePath;
                VersionText = SafeVersionText(instance);
                ModBackup.BackupContext context = ModBackup.ContextFromInstance(instance);
                ModBackup.BackupItem item = ModBackup.CreateLinkPack(context, instance, CancellationToken.None, null);
                PackagePath = item.FilePath;
                PackagedInstances.Add(instance.Name);
                SetPackageState("已生成（未分发），进入大厅后自动放出");
                Logger.Info($"联机：启动前已生成联机包 {PackagePath}（{item.Size / 1024d / 1024d:0.0} MB）");
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：启动前生成联机包失败");
                SetPackageState("生成失败：" + ex.Message);
                string message = "联机包生成失败：" + ex.Message + "\n游戏仍会继续启动，成员这次拿不到联机包。";
                ModBase.RunInUi(() => ModMain.Hint(message, ModMain.HintType.Red));
            }
            finally
            {
                RaiseChanged();
            }
        }

        /// <summary>大厅就绪后，把启动前打好的包放出去（只放一次）。</summary>
        public static void TryPublishPrebuiltPackage()
        {
            if (!ModLinkSession.IsHost || ModLinkSession.CurrentStage != ModLinkSession.Stage.Ready)
                return;
            if (_packaging)
                return;
            string path = PackagePath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return;
            if (_publishedPath.Equals(path, StringComparison.OrdinalIgnoreCase) || ModLinkPack.HostPackageReady)
                return;
            _publishedPath = path;
            Logger.Info($"联机：大厅已就绪，放出启动前生成的联机包 {Path.GetFileName(path)}");
            ModLinkPack.PublishHostPackage(path);
        }

        #endregion

        #region 文件记录与联机包

        /// <summary>
        /// 记录实际启动实例的文件（房主侧）：后台扫一遍完整清单写到房间目录，
        /// 再按这份清单生成联机导入包。全程不阻塞界面，失败只记日志。
        /// </summary>
        private static void StartRecordFiles()
        {
            if (string.IsNullOrEmpty(InstancePath) || !Directory.Exists(InstancePath))
                return;
            if (_recording)
                return;
            _recording = true;
            string instanceName = InstanceName;
            string instancePath = InstancePath;
            ModMinecraft.McInstance instance = _instance;
            int pid = _pid;
            SetPackageState("正在记录文件…");
            new Thread(() =>
            {
                try
                {
                    ModLinkSync.Manifest manifest = ModLinkSync.Scan(instancePath, instanceName,
                        VersionText, fullGame: true, withFingerprint: true);
                    if (pid != _pid)
                        return; // 期间换了实例，这份记录作废
                    Directory.CreateDirectory(RoomFolder);
                    string path = Path.Combine(RoomFolder, "manifest.json");
                    ModLinkSync.SaveManifest(manifest, path);
                    ManifestPath = path;
                    ManifestFiles = manifest.Files.Count;
                    SetPackageState("清单已生成，准备打包…");
                    RaiseChanged();
                    PreparePackage(instance);
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "联机：记录实例文件失败");
                    SetPackageState("记录文件失败：" + ex.Message);
                    RaiseChanged();
                }
                finally
                {
                    _recording = false;
                }
            })
            { IsBackground = true }.Start();
        }

        /// <summary>
        /// 生成联机导入包（房主侧）。生成后状态为「已生成（未分发）」——
        /// 按需求先不主动推给成员，等成员来取或房主点分发。
        /// </summary>
        public static void PreparePackage(ModMinecraft.McInstance instance = null)
        {
            instance ??= _instance;
            if (instance is null || _packaging)
                return;
            if (PackagedInstances.Contains(instance.Name))
            {
                if (string.IsNullOrEmpty(PackageState))
                    SetPackageState("已生成（未分发）");
                RaiseChanged();
                return;
            }
            _packaging = true;
            string instanceName = instance.Name;
            SetPackageState("正在生成联机包…");
            RaiseChanged();
            new Thread(() =>
            {
                try
                {
                    ModBackup.BackupContext context = ModBackup.ContextFromInstance(instance);
                    ModBackup.BackupItem item = ModBackup.CreateLinkPack(context, instance, CancellationToken.None, null);
                    PackagePath = item.FilePath;
                    SetPackageState("已生成（未分发）");
                    PackagedInstances.Add(instanceName);
                    Logger.Info($"联机：已生成联机导入包 {PackagePath}（{item.Size / 1024d / 1024d:0.0} MB）");
                    // 房主只把整包放出来，不做清单对比 / 逐文件授权；成员整包下载后走常规导入
                    ModLinkPack.PublishHostPackage(item.FilePath);
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "联机：生成联机包失败");
                    SetPackageState("生成失败：" + ex.Message);
                }
                finally
                {
                    _packaging = false;
                    RaiseChanged();
                }
            })
            { IsBackground = true }.Start();
        }

        #endregion

        #region 本机状态上报（协议 c:member_state）

        /// <summary>
        /// 找本机的联机实例：联机实例根下 <c>versions</c> 里最近写入的那个实例名；没有则返回空。
        /// 成员把联机包装进这个根之后，这里才会有值。
        /// </summary>
        public static string FindLinkInstance()
        {
            try
            {
                string versions = Path.Combine(InstancesRoot, "versions");
                if (!Directory.Exists(versions))
                    return "";
                DirectoryInfo newest = null;
                foreach (DirectoryInfo dir in new DirectoryInfo(versions).EnumerateDirectories())
                {
                    if (newest is null || dir.LastWriteTimeUtc > newest.LastWriteTimeUtc)
                        newest = dir;
                }
                return newest?.Name ?? "";
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：扫描联机实例失败");
                return "";
            }
        }

        /// <summary>
        /// 组一份本机状态（游戏是否在跑 / 联机实例 / 联机包同步），由加入侧每 5 秒随心跳上报给房主。
        /// 房主自己也会读它来填大厅里的「本机」卡片。
        /// </summary>
        public static ModLinkScaffold.MemberState BuildMemberState()
        {
            string linkInstance = FindLinkInstance();
            return new ModLinkScaffold.MemberState
            {
                MachineId = ModLinkScaffold.GetMachineId(),
                Name = ModLinkSession.LocalDisplayName,
                GameRunning = HasGame,
                GameInstance = InstanceName,
                GameVersion = VersionText,
                GamePort = LanPort,
                HasLinkInstance = !string.IsNullOrEmpty(linkInstance),
                LinkInstanceName = linkInstance,
                PackState = ModLinkPack.MemberPackState,
                PackPercent = ModLinkPack.MemberPackPercent,
                PackSize = ModLinkPack.MemberPackSize,
                Time = DateTime.Now
            };
        }

        #endregion

        #region 通知

        private static void RaiseChanged()
        {
            Action handler = Changed;
            if (handler is null)
                return;
            try
            {
                ModBase.RunInUi(() => handler());
            }
            catch
            {
                // 界面尚未就绪时忽略
            }
        }

        #endregion

    }
}
