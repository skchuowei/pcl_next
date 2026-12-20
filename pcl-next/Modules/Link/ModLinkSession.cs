using System;
using MeloongCore;
using MeloongCore.Extensions;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PCL
{

    /// <summary>
    /// 联机会话（pcl-next 自研）：负责建房 / 加入 / 退出，以及对外暴露状态。
    /// <para>
    /// 传输层只用 EasyTier 公共节点：房主与加入者各自起一个 EasyTier 进程，通过框架内的
    /// 端口白名单 + 端口转发把房主本机的 MC 服务器端口映射到加入者的本地端口。
    /// 没有任何中心服务器，也不需要账号身份。
    /// </para>
    /// </summary>
    public static class ModLinkSession
    {

        #region 常量与状态

        /// <summary>当前角色。</summary>
        public enum Role
        {
            None,
            Host,
            Joiner
        }

        /// <summary>当前阶段。</summary>
        public enum Stage
        {
            Idle,
            Preparing,
            Connecting,
            Ready,
            Failed
        }

        // 房主在 overlay 里的固定地址不再写死：由 LobbyTarget.OverlayIp 提供
        // （pcl-next 大厅 10.114.114.114 / PCL2-CE 10.114.51.41 / 陶瓦 10.144.144.1）。

        /// <summary>联机是否处于活动状态（准备中、连接中或已就绪）。</summary>
        public static bool IsActive =>
            CurrentRole != Role.None &&
            (CurrentStage == Stage.Preparing || CurrentStage == Stage.Connecting || CurrentStage == Stage.Ready);

        /// <summary>当前角色。</summary>
        public static Role CurrentRole { get; private set; } = Role.None;

        /// <summary>当前阶段。</summary>
        public static Stage CurrentStage { get; private set; } = Stage.Idle;

        /// <summary>状态文案（直接显示在界面上）。</summary>
        public static string StatusText { get; private set; } = "未连接";

        /// <summary>邀请码（房主就绪后有效）。</summary>
        public static string InviteCode { get; private set; } = "";

        /// <summary>房主的 MC 服务器端口。</summary>
        public static int HostServerPort { get; private set; }

        /// <summary>加入者本地可用的连接端口（加入就绪后有效）。</summary>
        public static int LocalJoinPort { get; private set; }

        /// <summary>
        /// 房主当前游戏槽位的 MC 端口；0 表示房主还没开局域网（房间在，但没开服）。
        /// 加入侧由 <c>c:game_info</c> 轮询同步，房主换实例后会自动更新。
        /// </summary>
        public static int GamePort { get; private set; }

        /// <summary>房主当前游戏槽位的实例名（加入侧来自协议，房主侧来自实际启动实例）。</summary>
        public static string GameInstance { get; private set; } = "";

        /// <summary>房主当前游戏槽位的版本文案（人读）。</summary>
        public static string GameVersion { get; private set; } = "";

        /// <summary>端口是怎么来的：日志 / 进程端口 / 手动 / 协议。</summary>
        public static string GamePortSource { get; private set; } = "";

        /// <summary>房主是否已经有可连的游戏端口。</summary>
        public static bool GameRunning => GamePort > 0;

        /// <summary>加入侧：房主在 overlay 上的地址，用于下载联机包等一次性传输。</summary>
        public static string HostOverlayIp { get; private set; } = "";

        /// <summary>最近一次错误信息。</summary>
        public static string LastError { get; private set; } = "";

        /// <summary>房主的「同网络直连地址」（IP:端口），公共节点不可用时可用它直连。</summary>
        public static string HostDirectAddress { get; private set; } = "";

        /// <summary>
        /// 房间首次进入「已就绪」的时刻（本地时间）。用于界面显示「联机时长」；
        /// 未就绪或已退房时是 <see cref="DateTime.MinValue"/>。
        /// </summary>
        public static DateTime ReadyAt { get; private set; }

        /// <summary>本次联机已持续的时长（从首次就绪算起，未就绪为零）。</summary>
        public static TimeSpan Elapsed =>
            ReadyAt == DateTime.MinValue ? TimeSpan.Zero : DateTime.Now - ReadyAt;

        /// <summary>
        /// 进入「已就绪」：只在第一次就绪时记下时间，重建联机网络 / 重开游戏都不重新计时。
        /// </summary>
        private static void MarkReady()
        {
            if (ReadyAt == DateTime.MinValue)
                ReadyAt = DateTime.Now;
            CurrentStage = Stage.Ready;
        }

        /// <summary>状态变化通知（已切回 UI 线程）。</summary>
        public static event Action Changed;

        /// <summary>
        /// 加入侧连房主协议服务的尝试次数。第一次失败通常只是「房主的 core 刚重启 / 转发刚建好」，
        /// 立刻判定失败会把偶发窗口当成网络问题报给用户。
        /// </summary>
        private const int ScaffoldJoinAttempts = 3;

        /// <summary>
        /// 房主解散房间后留给成员读通知的宽限窗口。必须覆盖一次心跳周期（成员 5 秒一次
        /// <c>c:player_ping</c>），否则客人只看到连接被关掉，界面延迟照旧正常、也不知道房间没了。
        /// </summary>
        private const int RoomCloseGraceMs = 8000;

        private static CancellationTokenSource _cts;
        private static int _rpcPort;
        private static string _networkName;
        private static string _networkSecret;
        private static string _directPeer = "";
        /// <summary>当前使用的大厅参数（建房时按互通设置生成，加入时按邀请码推导）。</summary>
        private static LobbyTarget _target;

        /// <summary>房主侧启动联机模块时用的参数：模块被外部结束时按同一份参数原地重启。</summary>
        private static List<string> _hostArgs;

        /// <summary>联机模块自动重启是否正在进行（避免退出事件重入）。</summary>
        private static volatile bool _restarting;

        /// <summary>本次建房已经自动重启过几次联机模块。</summary>
        private static int _restartCount;
        /// <summary>成员侧补查房主 MC 端口是否正在执行（避免大厅 0.5 秒刷新叠出多个查询）。</summary>
        private static bool _portRefreshBusy;
        private static DateTime _portRefreshAt = DateTime.MinValue;

        /// <summary>PCL2-CE 协议（Scaffolding）：房主侧服务实例。</summary>
        private static ModLinkScaffold.Server _scaffoldServer;
        /// <summary>房主侧最近一次登记的联机包元信息（用于只改状态文案时保留可下载字段）。</summary>
        private static LinkPackInfo _lastPack;
        /// <summary>加入侧：联机包下载用过的 overlay 端口转发（远端端口 → 本地端口）。</summary>
        private static readonly Dictionary<int, int> _packForwardPorts = new Dictionary<int, int>();
        /// <summary>PCL2-CE 协议（Scaffolding）：加入侧客户端实例。</summary>
        private static ModLinkScaffold.Client _scaffoldClient;

        /// <summary>准入网关：房主侧实例（p-next 大厅且启用网关时非 null）。</summary>
        private static PCL.Core.Link.PclLinkGate.Host _gateHost;
        /// <summary>准入网关：加入侧隧道实例。</summary>
        private static PCL.Core.Link.PclLinkGate.Client _gateClient;

        /// <summary>当前大厅成员（含房主自己）；拿不到时为 null，界面按「暂无」显示。</summary>
        private static volatile List<ModLinkScaffold.PlayerInfo> _players;

        /// <summary>由邀请码派生的房间号（双方一致，仅用于口头核对）。</summary>
        public static string RoomNumber { get; private set; } = "";

        #endregion

        #region 房间信息（供房间卡片读取）

        /// <summary>当前大厅成员快照（按姓名排序，房主始终在最前）。</summary>
        public static IReadOnlyList<ModLinkScaffold.PlayerInfo> Players => _players ?? NoPlayers;

        private static readonly IReadOnlyList<ModLinkScaffold.PlayerInfo> NoPlayers =
            new List<ModLinkScaffold.PlayerInfo>();

        /// <summary>
        /// 只连上了 EasyTier overlay、但没在大厅协议里登记过的远端节点数（房主侧有效）。
        /// 这类节点不算成员，只用于提示「有人到网络层了但没握手成功」。
        /// </summary>
        public static int NetworkNodeCount { get; private set; }

        /// <summary>
        /// 当前 EasyTier 链路的概况（大厅「延迟」行的 Info 用）：
        /// 加入侧显示与房主「直连 / 中继」，房主侧显示「直连 N · 中继 M」；还没测到为空串。
        /// </summary>
        public static string LinkPathSummary { get; private set; } = "";

        /// <summary>本机是否为房主。</summary>
        public static bool IsHost => CurrentRole == Role.Host;

        /// <summary>与房主的延迟（毫秒）；房主自己或暂未测到为 -1。</summary>
        public static int HostPingMs => IsHost ? -1 : _scaffoldClient?.HostPingMs ?? -1;

        /// <summary>本机的显示名（大厅里给自己的那一行、上报状态时用）。</summary>
        public static string LocalDisplayName => GetDisplayName();

        /// <summary>房主的显示名（加入侧从协议档案里取，房主侧是本机的显示名）。</summary>
        public static string HostDisplayName
        {
            get
            {
                if (IsHost)
                    return GetDisplayName();
                foreach (ModLinkScaffold.PlayerInfo player in Players)
                    if (player.IsHost)
                        return player.Name;
                return "";
            }
        }

        /// <summary>房主的机器识别码（房间卡片上的「房主 ID」）。</summary>
        public static string HostMachineId
        {
            get
            {
                if (IsHost)
                    return ModLinkScaffold.GetMachineId();
                foreach (ModLinkScaffold.PlayerInfo player in Players)
                    if (player.IsHost)
                        return player.MachineId;
                return "";
            }
        }

        /// <summary>房主把某个成员移出大厅；只有房主且该成员不是房主自己时有效。</summary>
        public static bool KickPlayer(string machineId)
        {
            ModLinkScaffold.Server server = _scaffoldServer;
            if (server is null || string.IsNullOrEmpty(machineId))
                return false;
            bool kicked = server.Kick(machineId);
            if (kicked)
            {
                RefreshHostPlayers();
                RaiseChanged();
            }
            return kicked;
        }

        #endregion

        #region 对外操作

        /// <summary>创建房间（本机作为房主）。</summary>
        /// <remarks>
        /// 仅 <b>pcl-next 自研大厅</b> 可以先建房后开服：房间与游戏实例解耦，建房成功后再去启动游戏、
        /// 由 <see cref="PublishGamePort"/> 把探测到的端口统一发布给成员。
        /// 互通大厅（PCL2-CE / 陶瓦）必须自带端口，走 <see cref="CreateAsync"/>。
        /// </remarks>
        public static Task CreateRoomAsync()
        {
            return RunAsync(true, 0, null);
        }

        /// <summary>创建房间并直接指定端口（陶瓦 / 旧数字码等端口写在码里的大厅仍走这里）。</summary>
        public static Task CreateAsync(ushort serverPort)
        {
            return RunAsync(true, serverPort, null);
        }

        /// <summary>加入房间。</summary>
        /// <param name="code">房主给出的邀请码。</param>
        /// <param name="directPeer">可选：房主的直连地址（IP:端口），公共节点不可达时使用。</param>
        public static Task JoinAsync(string code, string directPeer = "")
        {
            _directPeer = (directPeer ?? "").Trim();
            return RunAsync(false, 0, code);
        }

        /// <summary>
        /// 房主发布当前游戏端口：写进 Scaffolding 服务与准入网关，成员随即能连上。
        /// 换实例 / 重开世界后再调一次即可，房间本身不动。
        /// </summary>
        public static void PublishGamePort(int port, string source, string instance = "", string version = "")
        {
            if (!IsHost || port <= 0 || port > 65535)
                return;
            GamePort = port;
            GamePortSource = string.IsNullOrEmpty(source) ? "手动" : source;
            if (!string.IsNullOrEmpty(instance))
                GameInstance = instance;
            if (!string.IsNullOrEmpty(version))
                GameVersion = version;
            HostServerPort = port;
            try
            {
                _scaffoldServer?.SetGameInfo(port, GameInstance, GameVersion);
                _gateHost?.SetTargetPort(port);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：发布游戏端口失败");
            }
            SetStatus($"游戏已开服（{GameInstance}，端口 {port}，{GamePortSource}）。成员可直接连接。");
            RaiseChanged();
        }

        /// <summary>房主侧：把联机包元信息登记到协议服务，成员即可看到「可下载」。</summary>
        /// <param name="state">可选的状态文案（未就绪原因），成员侧会把它显示出来，方便远程定位房主侧卡在哪。</param>
        public static void PublishHostPackageInfo(string name, long size, string sha256, int port, string state = "")
        {
            if (!IsHost)
                return;
            try
            {
                _lastPack = new LinkPackInfo
                {
                    Available = !string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(sha256) && port > 0,
                    Name = name ?? "",
                    Size = size,
                    Sha256 = sha256 ?? "",
                    Port = port,
                    State = state ?? ""
                };
                _scaffoldServer?.SetPackInfo(_lastPack);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：登记联机包元信息失败");
            }
            RaiseChanged();
        }

        /// <summary>
        /// 房主侧：只更新联机包的状态文案（不动可下载元信息），成员侧能因此看到「正在生成 / 生成失败：…」。
        /// 房主侧打包流程没有日志可查时，这条文案就是唯一能远程传递的线索。
        /// </summary>
        public static void PublishHostPackState(string state)
        {
            if (!IsHost)
                return;
            LinkPackInfo last = _lastPack;
            _lastPack = new LinkPackInfo
            {
                Available = last?.Available ?? false,
                Name = last?.Name ?? "",
                Size = last?.Size ?? 0,
                Sha256 = last?.Sha256 ?? "",
                Port = last?.Port ?? 0,
                State = state ?? ""
            };
            try
            {
                _scaffoldServer?.SetPackInfo(_lastPack);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：更新联机包状态失败");
            }
        }

        /// <summary>
        /// 加入侧：为下载联机包补一条 overlay 端口转发，返回可以直接连的本地地址。
        /// <para>
        /// EasyTier 用的是 <c>--no-tun</c>，本机没有 overlay 路由，直连 10.x 的 25566 会一直超时；
        /// 协议端口与 MC 端口都是靠 <c>port-forward</c> 转出来的，联机包直传口也必须照做。
        /// </para>
        /// </summary>
        public static async Task<string> EnsureHostPackEndpointAsync(int remotePort, CancellationToken ct)
        {
            string ip = HostOverlayIp;
            if (string.IsNullOrEmpty(ip))
                throw new Exception("还没有连上房主，拿不到 overlay 地址");
            lock (_packForwardPorts)
            {
                if (_packForwardPorts.TryGetValue(remotePort, out int cached))
                    return "127.0.0.1:" + cached;
            }
            int local = ModLinkEasyTier.FindFreePort();
            await ModLinkEasyTier.AddPortForwardAsync(_rpcPort, "tcp", local, ip, remotePort, ct).ConfigureAwait(false);
            lock (_packForwardPorts)
                _packForwardPorts[remotePort] = local;
            return "127.0.0.1:" + local;
        }

        /// <summary>加入侧：向房主询问联机包元信息；房主不是 pcl-next 时返回 null。</summary>
        public static LinkPackInfo GetHostPackInfo()
        {
            ModLinkScaffold.Client client = _scaffoldClient;
            if (client is null)
                return null;
            try
            {
                return client.GetPackInfo();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：查询联机包失败");
                return null;
            }
        }

        /// <summary>
        /// 加入侧：把本机进服结果回报给房主。
        /// 成功时只报「已进服」；失败时由 <see cref="ModLinkJoin"/> 先在后台跑完分析，
        /// 这里只负责把它端出去。
        /// </summary>
        public static void ReportJoinResult(string state, string reason, string category, string suggestion,
            string evidence)
        {
            if (CurrentRole != Role.Joiner)
                return;
            ModLinkScaffold.Client client = _scaffoldClient;
            if (client is null)
                return;
            client.ReportJoin(state, reason, category, suggestion, evidence);
        }

        /// <summary>房主侧：读取所有成员的进服结果。</summary>
        public static IReadOnlyList<ModLinkScaffold.JoinReport> JoinReports
        {
            get
            {
                ModLinkScaffold.Server server = _scaffoldServer;
                return server is null ? Array.Empty<ModLinkScaffold.JoinReport>() : server.JoinReports;
            }
        }

        /// <summary>房主侧：取某位成员的进服结果（没有回报时返回 null）。</summary>
        public static ModLinkScaffold.JoinReport GetJoinReport(string machineId)
        {
            return _scaffoldServer?.GetJoinReport(machineId);
        }

        /// <summary>
        /// 取大厅里某个成员上报的本机状态（游戏 / 联机实例 / Mod 同步）。
        /// 房主读服务端缓存；加入侧从玩家列表（<c>c:player_profiles_list</c>）里取；没有时返回 null。
        /// </summary>
        public static ModLinkScaffold.MemberState GetMemberState(string machineId)
        {
            if (string.IsNullOrEmpty(machineId))
                return null;
            if (_scaffoldServer is not null)
            {
                ModLinkScaffold.MemberState hostState = _scaffoldServer.GetMemberState(machineId);
                if (hostState is not null)
                    return hostState;
            }
            foreach (ModLinkScaffold.PlayerInfo player in Players)
            {
                if (player.MachineId == machineId)
                    return player.State;
            }
            return null;
        }

        /// <summary>房主关服 / 退出游戏：端口失效，但房间保留。</summary>
        public static void ClearGamePort()
        {
            if (!IsHost)
                return;
            GamePort = 0;
            GamePortSource = "";
            HostServerPort = 0;
            try
            {
                _scaffoldServer?.SetGameInfo(0, GameInstance, GameVersion);
                _gateHost?.SetTargetPort(0);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：撤销游戏端口失败");
            }
            SetStatus("房主已关服，等待开新局（房间仍在大厅里）。");
            RaiseChanged();
        }

        /// <summary>退出房间 / 取消正在进行的联机操作。</summary>
        public static void Leave()
        {
            try { _cts?.Cancel(); } catch { /* 忽略 */ }
            _cts = null;
            // 房主解散房间：先在协议里写「房间已解散」，再拆监听与联机模块。
            // 客人是 5 秒一次轮询的，直接关服务只会让它们看到连接错误，界面上延迟还可能是正常的。
            ModLinkScaffold.Server closingServer = _scaffoldServer;
            _scaffoldServer = null;
            _lastPack = null;
            lock (_packForwardPorts) _packForwardPorts.Clear();
            bool notifyGuests = closingServer is not null && CurrentRole == Role.Host && closingServer.GuestCount > 0;
            if (notifyGuests)
                closingServer.NotifyRoomClosed("房主已关闭房间，房间已解散");
            StopScaffold();
            try { _gateClient?.Dispose(); } catch { /* 忽略 */ }
            _gateClient = null;
            try { _gateHost?.Dispose(); } catch { /* 忽略 */ }
            _gateHost = null;
            ModLinkEasyTier.ProcessExited -= OnEasyTierExited;
            _hostArgs = null;
            _restarting = false;
            _restartCount = 0;
            if (notifyGuests)
            {
                // 宽限窗口（覆盖一次心跳）：等客人读到解散通知后，再真正停监听与联机模块。
                // 宽限期内如果已经开了新房间，就什么都不用拆——新的 core 会顶掉旧的。
                ModLinkScaffold.Server serverToClose = closingServer;
                _ = Task.Run(async () =>
                {
                    try { await Task.Delay(RoomCloseGraceMs).ConfigureAwait(false); } catch { /* 忽略 */ }
                    if (IsActive)
                        return;
                    try { serverToClose.Dispose(); } catch { /* 忽略 */ }
                    ModLinkEasyTier.Stop();
                    Logger.Info("联机：解散宽限期结束，联机模块已停止");
                });
            }
            else
            {
                try { closingServer?.Dispose(); } catch { /* 忽略 */ }
                ModLinkEasyTier.Stop();
            }
            // 退房时撤掉联机包服务、把版本文件夹还原成进房前的那个
            try { ModLinkPack.OnLobbyLeave(); } catch (Exception ex) { Logger.Warn(ex, "联机：退房清理联机包失败"); }
            // 作废正在进行的「进服守候」，避免把主动退房报成进服失败
            ModLinkJoin.CancelWatch();
            CurrentRole = Role.None;
            CurrentStage = Stage.Idle;
            ReadyAt = DateTime.MinValue;
            InviteCode = "";
            LocalJoinPort = 0;
            HostServerPort = 0;
            GamePort = 0;
            GameInstance = "";
            GameVersion = "";
            GamePortSource = "";
            _announcedGamePort = 0;
            HostOverlayIp = "";
            HostDirectAddress = "";
            _directPeer = "";
            _networkName = null;
            _networkSecret = null;
            _target = null;
            _players = null;
            NetworkNodeCount = 0;
            LinkPathSummary = "";
            RoomNumber = "";
            _roomTickStarted = false;
            StatusText = "未连接";
            RaiseChanged();
        }

        #endregion

        #region 内部流程

        private static async Task RunAsync(bool asHost, int serverPort, string code)
        {
            if (IsActive)
                Leave();
            CancellationTokenSource cts = new CancellationTokenSource();
            _cts = cts;
            CancellationToken ct = cts.Token;
            CurrentRole = asHost ? Role.Host : Role.Joiner;
            CurrentStage = Stage.Preparing;
            LastError = "";
            // 房主/加入者都挂上：模块意外退出时房主自动重启、加入侧明确报断线，不再静默变空
            ModLinkEasyTier.ProcessExited -= OnEasyTierExited;
            ModLinkEasyTier.ProcessExited += OnEasyTierExited;
            _restarting = false;
            _restartCount = 0;
            InviteCode = "";
            LocalJoinPort = 0;
            SetStatus(asHost ? "正在准备创建房间…" : "正在准备加入房间…");
            try
            {
                await ModLinkEasyTier.EnsureAsync(SetStatus, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                    return;
                if (asHost)
                    await StartHostAsync(serverPort, ct).ConfigureAwait(false);
                else
                    await StartJoinerAsync(code, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Leave();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "联机启动失败");
                ModLinkEasyTier.Stop();
                CurrentStage = Stage.Failed;
                LastError = SimplifyError(ex);
                SetStatus("联机失败：" + LastError);
            }
        }

        private static async Task StartHostAsync(int serverPort, CancellationToken ct)
        {
            HostServerPort = serverPort;
            // 按「互通目标」生成邀请码与大厅参数（pcl-next / PCL2-CE（U/ 码）/ 陶瓦）
            (_target, InviteCode) = ModLinkInterop.BuildHost(ModLinkInterop.GetHostKind(), (ushort)Math.Max(0, serverPort));
            if (_target.Kind != LobbyKind.PclNext && Settings.Get<bool>("LinkSecureMode"))
            {
                // 对方客户端不开 Noise 握手，开了反而连不上：这里明确告诉用户「开关被忽略了」
                ModMain.Hint("安全模式只对 pcl-next 大厅生效，当前互通目标已忽略该设置", ModMain.HintType.Blue);
            }
            _networkName = _target.FullNetworkName;
            _networkSecret = _target.NetworkSecret;
            Logger.Info($"联机大厅：{_target.KindName}，网络名 {_target.FullNetworkName}，邀请码 {_target.OriginalCode}");
            // 端口不在码里的大厅（pcl-next 新码、PCL2-CE 的 U/ 码）都要起 Scaffolding 服务：
            // 一是把 MC 端口发布给加入者，二是维护成员列表
            bool scaffold = _target.PublishPort;
            string hostPrefix = _target.Kind == LobbyKind.PclCeScaffold
                ? ModLinkScaffold.HostnamePrefix
                : ModLinkScaffold.PclNextHostnamePrefix;
            int scaffoldPort = scaffold ? ModLinkEasyTier.FindFreePort() : 0;
            // 准入网关：只对 p-next 大厅启用（协议在，才谈得上「先登记再放行」）。
            // 启用后 overlay 上不再直接放行 MC 端口，只有协议端口与网关端口可入。
            bool useGate = scaffold && _target.Kind == LobbyKind.PclNext;
            int gatePort = useGate ? ModLinkEasyTier.FindFreePort() : 0;
            // PCL2-CE 的加入者在连上大厅那一刻只问一次 MC 端口，之后不会再问。
            // 所以给它一个固定「大厅端口」，由房主本地转发到真正开局域网的端口：
            // 房主可以先建房后开服，换世界 / 重开服也不会让 CE 端失联。
            int announcePort = scaffold && !useGate ? ModLinkEasyTier.FindFreePort() : 0;
            _rpcPort = ModLinkEasyTier.FindFreePort();
            int listenPort = ModLinkEasyTier.FindFreePort();
            List<string> args = BuildBaseArguments(_target, _rpcPort, listenPort);
            args.Add("-i");
            args.Add(_target.OverlayIp);
            args.Add("--hostname");
            // 对方靠「前缀 + 协议端口」认出房主，这个主机名不能换成自定义名
            args.Add(scaffold ? hostPrefix + scaffoldPort : GetHostname("Server"));
            if (scaffold)
            {
                // 协议端口必须放行：加入者要先连上大厅才能问端口、领凭据
                args.Add("--tcp-whitelist");
                args.Add(scaffoldPort.ToString());
                args.Add("--udp-whitelist");
                args.Add(scaffoldPort.ToString());
                // 联机包一次性直传端口也放行：房主只提供这一个只读文件，
                // 不做清单对比、不做逐文件授权；成员下载完自己走常规导入流程。
                args.Add("--tcp-whitelist");
                args.Add(ModLinkTransfer.DefaultPort.ToString());
            }
            if (useGate)
            {
                // 走网关：只放行网关端口，MC 端口不进 overlay 白名单。
                // 这样房主换游戏 / 换端口都不需要重启 EasyTier，房间不会断。
                args.Add("--tcp-whitelist");
                args.Add(gatePort.ToString());
            }
            else if (announcePort > 0)
            {
                // CE 互通：只放行固定大厅端口（转发器会把连接转到当前 MC 端口），
                // 真实 MC 端口不进白名单——成员拿到的端口本来就不是它。
                args.Add("--tcp-whitelist");
                args.Add(announcePort.ToString());
                args.Add("--udp-whitelist");
                args.Add(announcePort.ToString());
            }
            else if (serverPort > 0)
            {
                args.Add("--tcp-whitelist");
                args.Add(serverPort.ToString());
                args.Add("--udp-whitelist");
                args.Add(serverPort.ToString());
            }
            else
            {
                // 互通大厅（端口写在码里）本来就必须先有端口；真的没有时只放行协议端口，
                // 等开局域网后由 PublishGamePort 走端口转发补上。
                Logger.Warn("联机：建房时没有 MC 端口，overlay 只放行协议端口");
            }
            SetStatus("正在启动联机模块…");
            // 参数留一份，并联机模块退出回调：房间建好后模块若被外部结束（杀软误杀、
            // 同机另一个启动器清理、或自身 panic），界面只会变成「延迟 —、成员空、RPC 拒绝连接」。
            // 这里原地按同一份参数重启，房间号 / 邀请码 / 协议端口都不变，成员不用重新加房。
            _hostArgs = args;
            _restartCount = 0;
            ModLinkEasyTier.ProcessExited -= OnEasyTierExited;
            ModLinkEasyTier.ProcessExited += OnEasyTierExited;
            ModLinkEasyTier.Launch(args);
            RoomNumber = ModLinkInterop.RoomNumber(InviteCode);
            if (scaffold)
            {
                // 协议服务先起来，对方一连进来就能查到 MC 端口
                _scaffoldServer = new ModLinkScaffold.Server(scaffoldPort, serverPort, GetDisplayName(), announcePort);
                _scaffoldServer.PlayerJoined += _ => RaiseChanged();
                // 成员回报进服结果时立刻刷新房间成员列表，不用等 5 秒那一轮
                _scaffoldServer.JoinReported += report =>
                {
                    RaiseChanged();
                    if (!report.IsOk)
                        ModBase.RunInUi(() => ModMain.Hint(
                            $"{report.Name} 进服失败：{report.Reason}", ModMain.HintType.Red));
                };
                if (useGate)
                {
                    _gateHost = new PCL.Core.Link.PclLinkGate.Host(gatePort, serverPort, _networkSecret,
                        msg => Logger.Info("联机网关：" + msg));
                    _scaffoldServer.Gate = _gateHost;
                }
                _scaffoldServer.Start();
                if (useGate)
                {
                    _gateHost.Start();
                    Logger.Info($"联机：准入网关已启用（overlay 端口 {gatePort} → MC {serverPort}）");
                }
                RefreshHostPlayers();
            }
            else
            {
                // 自研 / 陶瓦大厅没有成员协议，房间里至少要让房主看到自己
                _players = new List<ModLinkScaffold.PlayerInfo>
                {
                    new ModLinkScaffold.PlayerInfo
                    {
                        Name = GetDisplayName(),
                        MachineId = ModLinkScaffold.GetMachineId(),
                        Vendor = ModLinkScaffold.DefaultVendor,
                        Kind = "HOST"
                    }
                };
            }
            SetStatus("正在等待联机网络就绪…");
            bool alive = await WaitAsync(() => ModLinkEasyTier.IsNodeAliveAsync(_rpcPort, ct), 30, ct).ConfigureAwait(false);
            if (!alive)
                throw new Exception("联机模块启动超时，可能是端口被占用或本机网络受限");
            HostDirectAddress = GetLanAddress() + ":" + listenPort;
            MarkReady();
            StartRoomTick(ct, true);
            if (_target.Kind == LobbyKind.PclCeScaffold)
                SetStatus($"房间已创建（{_target.KindName}，U/ 码" +
                          (serverPort > 0 ? $"，MC 端口 {serverPort}" : "，等待开局域网") +
                          "）。把这张 U/ 码发给 PCL2-CE 好友即可加入，端口由双方协议自动协商。" +
                          "若 CE 端一直停在「检测中」，说明两边没落在同一个 EasyTier 节点上：" +
                          $"让好友在 CE 的联机设置里把自定义节点填成 {ModLinkEasyTier.PublicPeers[0]} 再重试。");
            else
                SetStatus($"房间已创建（{_target.KindName}" +
                          (serverPort > 0 ? $"，服务器端口 {serverPort}" : "，等待开局域网") +
                          "）。现在可以回启动页选游戏并启动，开局域网后 PCL 会自动识别端口并发给成员。");
            // 公共节点不可用时给一句提示，避免误以为好友一定能连进来
            await Task.Delay(6000, ct).ConfigureAwait(false);
            bool relayed = await ModLinkEasyTier.HasInfrastructurePeerAsync(_rpcPort, ct).ConfigureAwait(false);
            if (CurrentStage == Stage.Ready && !relayed && GamePort == 0)
                SetStatus($"房间已创建（{_target.KindName}，等待开局域网）。当前尚未连上任何公共节点，若好友加不进来，请改用直连地址 {HostDirectAddress}。");
        }

        /// <summary>
        /// 房主侧联机模块意外退出时的自救：记录退出码与错误尾部 → 按原参数原地重启（最多 2 次）。
        /// <para>
        /// 房间的「身份」全在 EasyTier 参数里（网络名 / 密钥 / 主机名 / 协议端口 / RPC 端口），
        /// 同一个进程对象死掉后照原样再起一个，对成员来说房间号、邀请码、端口都没变，
        /// 只是短时间延迟测不到；不需要退房重开。
        /// </para>
        /// </summary>
        private static void OnEasyTierExited(int exitCode, string tail)
        {
            if (CurrentStage != Stage.Ready || _restarting)
                return;
            CancellationTokenSource cts = _cts;
            if (cts is null || cts.IsCancellationRequested)
                return;
            string reason = string.IsNullOrWhiteSpace(tail)
                ? $"退出码 {exitCode}"
                : $"退出码 {exitCode}：{TailOneLine(tail)}";
            if (!IsHost)
            {
                // 加入侧：本机模块退出 = 与房主的隧道已经没了，重起也要重做端口转发，
                // 与其半死不活地重连，不如明确告诉用户退出重加。
                Logger.Error("联机：加入侧联机模块退出（" + reason + "）");
                CurrentStage = Stage.Failed;
                LastError = "本机联机模块意外退出（" + reason + "）";
                SetStatus("联机已断开：" + LastError + "。请退出房间后重新加入。");
                ModBase.RunInUi(() => ModMain.Hint(
                    "本机联机模块意外退出，与房主的连接已断开，请退出房间后重新加入",
                    ModMain.HintType.Red));
                RaiseChanged();
                return;
            }
            List<string> args = _hostArgs;
            if (args is null)
                return;
            _restarting = true;
            Logger.Warn("联机：房间运行中联机模块退出（" + reason + "）");
            ModBase.RunInUi(() => ModMain.Hint(
                $"联机模块意外退出（{reason}），正在自动重启，房间不会解散",
                ModMain.HintType.Red));
            _ = Task.Run(async () =>
            {
                CancellationToken ct = cts.Token;
                try
                {
                    for (int attempt = 1; attempt <= 2; attempt++)
                    {
                        _restartCount++;
                        SetStatus($"联机模块意外退出（{reason}），正在第 {attempt} 次自动重启…");
                        RaiseChanged();
                        await Task.Delay(2000, ct).ConfigureAwait(false);
                        ModLinkEasyTier.Launch(args);
                        bool alive = await WaitAsync(
                            () => ModLinkEasyTier.IsNodeAliveAsync(_rpcPort, ct), 20, ct).ConfigureAwait(false);
                        if (!alive)
                            continue;
                        Logger.Info($"联机：联机模块已自动重启（第 {attempt} 次，{reason}）");
                        SetStatus($"联机模块已自动重启（原因：{reason}）。房间与邀请码保持不变。");
                        RaiseChanged();
                        return;
                    }
                    throw new Exception("连续重启仍无法连上联机模块 RPC");
                }
                catch (OperationCanceledException)
                {
                    // 退房打断，正常路径
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "联机：联机模块自动重启失败");
                    CurrentStage = Stage.Failed;
                    LastError = "联机模块退出且无法重启（" + reason + "）：" + SimplifyError(ex);
                    SetStatus("联机失败：" + LastError);
                    RaiseChanged();
                }
                finally
                {
                    _restarting = false;
                }
            }, CancellationToken.None);
        }

        /// <summary>把多行错误尾部压成一行，用于状态栏与提示气泡。</summary>
        private static string TailOneLine(string tail)
        {
            if (string.IsNullOrWhiteSpace(tail))
                return "";
            string oneLine = string.Join(" | ", tail
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .Where(line => line.Length > 0)
                .Take(3));
            return oneLine.Length > 220 ? oneLine.Substring(0, 220) + "…" : oneLine;
        }

        private static async Task StartJoinerAsync(string code, CancellationToken ct)
        {
            _target = ModLinkInterop.Parse(code, GetDirectPort());
            RoomNumber = ModLinkInterop.RoomNumber(_target.OriginalCode);
            // 端口不在码里（pcl-next 新码、PCL2-CE 的 U/ 码）：先连进网络，再向房主问端口
            if (_target.PublishPort)
            {
                await StartScaffoldJoinerAsync(ct).ConfigureAwait(false);
                return;
            }
            _networkName = _target.FullNetworkName;
            _networkSecret = _target.NetworkSecret;
            HostServerPort = _target.Port;
            GamePort = _target.Port;
            GamePortSource = "邀请码";
            GameInstance = _target.KindName;
            HostOverlayIp = _target.OverlayIp;
            Logger.Info($"联机大厅：{_target.KindName}，网络名 {_target.FullNetworkName}，房主端口 {_target.Port}");
            _rpcPort = ModLinkEasyTier.FindFreePort();
            int listenPort = ModLinkEasyTier.FindFreePort();
            LocalJoinPort = ModLinkEasyTier.FindFreePort();
            List<string> args = BuildBaseArguments(_target, _rpcPort, listenPort);
            args.Add("-d");
            args.Add("--hostname");
            args.Add(GetHostname("Client"));
            args.Add("--tcp-whitelist");
            args.Add("0");
            args.Add("--udp-whitelist");
            args.Add("0");
            args.Add("--port-forward");
            args.Add($"tcp://127.0.0.1:{LocalJoinPort}/{_target.OverlayIp}:{_target.Port}");
            args.Add("--port-forward");
            args.Add($"udp://127.0.0.1:{LocalJoinPort}/{_target.OverlayIp}:{_target.Port}");
            SetStatus($"正在启动联机模块并连接房主（{_target.KindName}）…");
            ModLinkEasyTier.Launch(args);
            bool connected = await WaitAsync(async () => await ModLinkEasyTier.GetPeerCountAsync(_rpcPort, ct).ConfigureAwait(false) >= 1, 45, ct).ConfigureAwait(false);
            if (!connected)
                throw new Exception("45 秒内没有连上房主，请确认邀请码是否最新，以及双方网络能否访问 EasyTier 公共节点");
            MarkReady();
            SetStatus($"已加入房间（{_target.KindName}）。在游戏里连接 127.0.0.1:{LocalJoinPort} 即可进入房主的服务器。");
            StartRoomTick(ct, false);
        }

        /// <summary>
        /// 加入「端口不在码里」的房间（pcl-next 新码、PCL2-CE 的 U/ 码）：
        /// 端口要向房主的 Scaffolding 服务问。
        /// 流程：先连进对方网络 → 从对方主机名拿到协议端口 → 问出 MC 端口 → 再把 MC 端口转发到本地。
        /// </summary>
        private static async Task StartScaffoldJoinerAsync(CancellationToken ct)
        {
            _networkName = _target.FullNetworkName;
            _networkSecret = _target.NetworkSecret;
            Logger.Info($"联机大厅：{_target.KindName}，网络名 {_target.FullNetworkName}，邀请码 {_target.OriginalCode}");
            string hostPrefix = _target.Kind == LobbyKind.PclCeScaffold
                ? ModLinkScaffold.HostnamePrefix
                : ModLinkScaffold.PclNextHostnamePrefix;
            _rpcPort = ModLinkEasyTier.FindFreePort();
            int listenPort = ModLinkEasyTier.FindFreePort();
            LocalJoinPort = ModLinkEasyTier.FindFreePort();
            int localScaffoldPort = ModLinkEasyTier.FindFreePort();
            List<string> args = BuildBaseArguments(_target, _rpcPort, listenPort);
            args.Add("-d");
            args.Add("--hostname");
            args.Add(GetHostname("Client"));
            args.Add("--tcp-whitelist");
            args.Add("0");
            args.Add("--udp-whitelist");
            args.Add("0");
            SetStatus($"正在启动联机模块并连接房主（{_target.KindName}）…");
            ModLinkEasyTier.Launch(args);
            SetStatus("正在等待房主进入网络…");
            (string Ip, int ScaffoldPort)? host = await WaitForHostAsync(45, ct, hostPrefix).ConfigureAwait(false);
            if (host is null)
                throw new Exception("45 秒内没有找到房主，请确认这张邀请码是否最新，以及双方网络能否访问 EasyTier 公共节点");
            HostOverlayIp = host.Value.Ip;
            SetStatus("已找到房主，正在查询服务器端口…");
            try
            {
                // 连协议服务要能扛住「房主那边的 core 刚重启 / 转发刚建立」这类短暂窗口：
                // 之前一次 RST 就直接判定失败，用户看到的是「网络环境不佳」，但往往 2 秒后重连就通了。
                // 这里最多试 3 轮，每轮重新发现房主（overlay IP 可能变）并新建一条本地转发端口。
                for (int attempt = 1; attempt <= ScaffoldJoinAttempts; attempt++)
                {
                    if (attempt > 1)
                    {
                        SetStatus($"房主协议服务暂无应答，正在第 {attempt} 次重连…");
                        await Task.Delay(2000, ct).ConfigureAwait(false);
                        (string Ip, int ScaffoldPort)? again = await WaitForHostAsync(10, ct, hostPrefix).ConfigureAwait(false);
                        if (again is not null)
                        {
                            host = again;
                            HostOverlayIp = host.Value.Ip;
                        }
                    }
                    int forwardPort = attempt == 1 ? localScaffoldPort : ModLinkEasyTier.FindFreePort();
                    try
                    {
                        await ModLinkEasyTier.AddPortForwardAsync(_rpcPort, "tcp", forwardPort, host.Value.Ip, host.Value.ScaffoldPort, ct).ConfigureAwait(false);
                        _scaffoldClient = new ModLinkScaffold.Client();
                        _scaffoldClient.Kicked += OnKickedByHost;
                        // 每次心跳顺带上报本机状态（游戏是否在跑 / 联机实例 / 联机包同步）
                        // 联机设置里关掉「上报本机状态」后不再上报，房主侧显示为未上报
                        _scaffoldClient.StateProvider = () => Settings.Get<bool>("LinkReportState")
                            ? ModLinkRuntime.BuildMemberState()
                            : null;
                        _scaffoldClient.Connect("127.0.0.1", forwardPort, GetDisplayName());
                        break;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, $"联机：第 {attempt} 次连接房主协议服务失败（{host.Value.Ip}:{host.Value.ScaffoldPort}）");
                        StopScaffold();
                        if (attempt >= ScaffoldJoinAttempts)
                            throw;
                    }
                }
                // pcl-next 允许「先建房、后开服」：房主此刻没开局域网时 c:server_port 回 32，
                // 加入者不能因此整个加入失败，先以端口 0 进大厅，等房主开放后自动补上。
                // PCL2-CE / 陶瓦 的码里必须带端口，没有端口就是真错误。
                bool pclNextRoom = _target.Kind == LobbyKind.PclNext;
                ushort mcPort = _scaffoldClient.TryGetServerPort(out ushort reportedPort) ? reportedPort : (ushort)0;
                if (mcPort == 0 && !pclNextRoom)
                    throw new Exception("房主没有给出有效的服务器端口（PCL2-CE / 陶瓦 大厅建房时必须先开局域网，请让房主开放后重发邀请码）");
                HostServerPort = mcPort;
                GamePort = mcPort;
                GamePortSource = mcPort > 0 ? "协议" : "";
                if (mcPort == 0)
                    SetStatus("房主还没开局域网：已先进入大厅，房主开放后会自动补上端口");
                PCL.Core.Link.PclLinkScaffoldClient.GateInfo gate = _scaffoldClient.GetGate();
                if (gate is not null && gate.Port > 0 && !string.IsNullOrEmpty(gate.Ticket))
                {
                    // 房主启用了准入网关：overlay 上 MC 端口不开放，只能经网关隧道进。
                    // EasyTier 以 --no-tun 运行，本机没有 overlay 路由，隧道客户端不能直连 10.x，
                    // 必须像协议端口、联机包直传口一样，先建一条本地 port-forward 再连 127.0.0.1。
                    SetStatus("房主启用了准入网关，正在进行认证…");
                    int gateForwardPort = ModLinkEasyTier.FindFreePort();
                    if (gateForwardPort == LocalJoinPort)
                        gateForwardPort = ModLinkEasyTier.FindFreePort(LocalJoinPort + 1);
                    await ModLinkEasyTier.AddPortForwardAsync(_rpcPort, "tcp", gateForwardPort,
                        host.Value.Ip, gate.Port, ct).ConfigureAwait(false);
                    _gateClient = new PCL.Core.Link.PclLinkGate.Client(LocalJoinPort, "127.0.0.1", gateForwardPort,
                        _networkSecret, gate.Ticket, msg => Logger.Info("联机网关：" + msg));
                    _gateClient.Start();
                    Logger.Info($"联机：已通过网关认证（本地 {LocalJoinPort} → 127.0.0.1:{gateForwardPort} → {host.Value.Ip}:{gate.Port}）");
                }
                else
                {
                    // 未启用网关（老房间 / 其他大厅）：沿用直接转发
                    if (mcPort > 0)
                    {
                        SetStatus($"房主服务器端口为 {mcPort}，正在建立游戏端口转发…");
                        await ModLinkEasyTier.AddPortForwardAsync(_rpcPort, "tcp", LocalJoinPort, host.Value.Ip, mcPort, ct).ConfigureAwait(false);
                        await ModLinkEasyTier.AddPortForwardAnyAsync(_rpcPort, "udp", LocalJoinPort, host.Value.Ip, mcPort, ct).ConfigureAwait(false);
                    }
                    // 端口为 0 时先不建转发，等 RefreshHostServerPortAsync 拿到端口再补
                }
            }
            catch
            {
                StopScaffold();
                throw;
            }
            MarkReady();
            SetStatus(HostServerPort > 0
                ? $"已加入房间（{_target.KindName}，房主 MC 端口 {HostServerPort}）。在游戏里连接 127.0.0.1:{LocalJoinPort} 即可进入房主的服务器。"
                : $"已加入房间（{_target.KindName}）。房主还没开局域网，开放后这里会自动拿到端口。");
            RefreshJoinerPlayers();
            StartRoomTick(ct, false);
        }

        /// <summary>
        /// 成员侧：房主还没开局域网时周期性补问 <c>c:server_port</c>。
        /// <para>
        /// pcl-next 允许「先建房、后开服」，加入时拿到 0 不算失败；房主开放局域网后这里补到端口，
        /// 需要直连时顺手补上游戏端口转发，大厅卡片随之从「等待房主开局域网」变成可连接。
        /// </para>
        /// </summary>
        public static async Task RefreshHostServerPortAsync()
        {
            if (CurrentRole != Role.Joiner || _target is null || _target.Kind != LobbyKind.PclNext)
                return;
            if (GamePort > 0 || _scaffoldClient is null || _rpcPort <= 0)
                return;
            if (_portRefreshBusy || (DateTime.UtcNow - _portRefreshAt).TotalSeconds < 3)
                return;
            _portRefreshBusy = true;
            _portRefreshAt = DateTime.UtcNow;
            try
            {
                if (!_scaffoldClient.TryGetServerPort(out ushort port) || port == 0)
                    return;
                HostServerPort = port;
                GamePort = port;
                GamePortSource = "协议";
                string ip = HostOverlayIp;
                if (_gateClient is null && !string.IsNullOrEmpty(ip))
                {
                    try
                    {
                        await ModLinkEasyTier.AddPortForwardAsync(_rpcPort, "tcp", LocalJoinPort, ip, port, CancellationToken.None).ConfigureAwait(false);
                        await ModLinkEasyTier.AddPortForwardAnyAsync(_rpcPort, "udp", LocalJoinPort, ip, port, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "联机：补建游戏端口转发失败");
                    }
                }
                Logger.Info($"联机：房主已开局域网，补到 MC 端口 {port}");
                SetStatus($"房主已开局域网（端口 {port}）。在游戏里连接 127.0.0.1:{LocalJoinPort} 即可进入。");
                RaiseChanged();
            }
            catch (LinkKickedException)
            {
                // 房间解散 / 被踢由心跳统一处理，这里不再重复报
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：补查房主 MC 端口失败");
            }
            finally
            {
                _portRefreshBusy = false;
            }
        }

        private static async Task<(string Ip, int ScaffoldPort)?> WaitForHostAsync(int timeoutSeconds, CancellationToken ct, string hostnamePrefix = null)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    (string Ip, int ScaffoldPort)? host = await ModLinkEasyTier.FindScaffoldHostAsync(_rpcPort, ct, hostnamePrefix).ConfigureAwait(false);
                    if (host is not null)
                        return host;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // 查询失败继续等
                }
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            return null;
        }

        /// <summary>房间成员/延迟的刷新循环是否已经起过（每次建连只起一条）。</summary>
        private static bool _roomTickStarted;

        /// <summary>起一条 5 秒一次的循环：房主侧刷新延迟表，加入侧刷新成员列表。</summary>
        private static void StartRoomTick(CancellationToken ct, bool asHost)
        {
            if (_roomTickStarted)
                return;
            _roomTickStarted = true;
            _ = Task.Run(async () =>
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(5000, ct).ConfigureAwait(false);
                        if (asHost)
                        {
                            List<ModLinkEasyTier.PeerNode> nodes =
                                await ModLinkEasyTier.GetPeerNodesAsync(_rpcPort, ct).ConfigureAwait(false);
                            Dictionary<string, int> latency = new Dictionary<string, int>();
                            foreach (ModLinkEasyTier.PeerNode node in nodes)
                            {
                                if (node.PingMs >= 0)
                                    latency[node.Ip] = node.PingMs;
                            }
                            _scaffoldServer?.ApplyLatency(latency);
                            SetLinkPath(SummarizeHostPath(nodes));
                            RefreshHostPlayers(nodes);
                        }
                        else
                        {
                            RefreshJoinerPlayers();
                            PollJoinerGameInfo();
                            // 加入侧也查一次 peer 表：只看房主那条的 cost，判断本机到房主是直连还是中继
                            List<ModLinkEasyTier.PeerNode> nodes =
                                await ModLinkEasyTier.GetPeerNodesAsync(_rpcPort, ct).ConfigureAwait(false);
                            SetLinkPath(SummarizeJoinerPath(nodes));
                        }
                        RaiseChanged();
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "联机：刷新房间成员失败");
                    }
                }
            }, CancellationToken.None);
        }

        /// <summary>更新链路概况；只在变化时写日志，避免每 5 秒一条刷屏。</summary>
        private static void SetLinkPath(string summary)
        {
            summary ??= "";
            if (summary == LinkPathSummary)
                return;
            LinkPathSummary = summary;
            if (summary.Length > 0)
                Logger.Info("联机：链路概况 " + summary);
        }

        /// <summary>房主侧：统计 overlay 里各远端成员到本机是直连（p2p）还是中继（relay(n)）。</summary>
        internal static string SummarizeHostPath(IReadOnlyList<ModLinkEasyTier.PeerNode> nodes)
        {
            int direct = 0, relay = 0;
            foreach (ModLinkEasyTier.PeerNode node in nodes ?? Array.Empty<ModLinkEasyTier.PeerNode>())
            {
                if (node.IsLocal || string.IsNullOrEmpty(node.Ip))
                    continue;
                if (node.IsDirect)
                    direct++;
                else if (node.IsRelayed)
                    relay++;
            }
            return direct + relay == 0 ? "" : $"直连 {direct} · 中继 {relay}";
        }

        /// <summary>
        /// 加入侧：看房主节点到本机的路径代价（按主机名前缀认房主）；
        /// 互通大厅主机名不带前缀，找不到时退回第一个远端节点兜底。
        /// </summary>
        internal static string SummarizeJoinerPath(IReadOnlyList<ModLinkEasyTier.PeerNode> nodes)
        {
            if (nodes is null || nodes.Count == 0)
                return "";
            string hostPrefix = _target is not null && _target.Kind == LobbyKind.PclCeScaffold
                ? ModLinkScaffold.HostnamePrefix
                : ModLinkScaffold.PclNextHostnamePrefix;
            ModLinkEasyTier.PeerNode hostNode = null;
            ModLinkEasyTier.PeerNode fallback = null;
            foreach (ModLinkEasyTier.PeerNode node in nodes)
            {
                if (node.IsLocal || string.IsNullOrEmpty(node.Ip))
                    continue;
                fallback ??= node;
                if (node.Hostname.StartsWith(hostPrefix, StringComparison.Ordinal))
                {
                    hostNode = node;
                    break;
                }
            }
            ModLinkEasyTier.PeerNode target = hostNode ?? fallback;
            if (target is null)
                return "";
            if (target.IsDirect)
                return "直连";
            if (target.IsRelayed)
                return "中继";
            return "";
        }

        /// <summary>加入侧上一次已经提示过的房主端口，避免每 5 秒重复弹提示。</summary>
        private static int _announcedGamePort;

        /// <summary>
        /// 加入侧跟随房主的游戏槽位：端口变了就更新界面并提示成员重新连接；
        /// 房主关服了就提示等下一局。协议不支持（互通大厅）时静默跳过。
        /// </summary>
        private static void PollJoinerGameInfo()
        {
            ModLinkScaffold.Client client = _scaffoldClient;
            if (client is null)
                return;
            GameSlotInfo info;
            try
            {
                info = client.GetGameInfo();
            }
            catch (LinkKickedException)
            {
                // 被踢由客户端心跳统一处理，这里不重复报
                return;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：查询房主游戏信息失败");
                return;
            }
            if (info is null)
                return;
            int port = info.Running ? info.Port : 0;
            bool changed = port != GamePort;
            GamePort = port;
            GameInstance = info.Instance;
            GameVersion = info.Version;
            GamePortSource = "协议";
            HostServerPort = port;
            if (!changed)
                return;
            if (port > 0)
            {
                SetStatus($"房主已开服（{info.Instance}，端口 {port}）。请回到游戏连接 127.0.0.1:{LocalJoinPort}。");
                if (_announcedGamePort != 0 && _announcedGamePort != port)
                {
                    string instance = info.Instance;
                    int joinPort = LocalJoinPort;
                    ModBase.RunInUi(() => ModMain.Hint(
                        $"房主换到了 {instance}，当前那一局会断开，游戏内重新连接 127.0.0.1:{joinPort} 即可。",
                        ModMain.HintType.Blue));
                }
                _announcedGamePort = port;
            }
            else
            {
                SetStatus("房主已关服，等他开新局（房间还在）。");
            }
            RaiseChanged();
        }

        private static void RefreshHostPlayers(IReadOnlyList<ModLinkEasyTier.PeerNode> nodes = null)
        {
            ModLinkScaffold.Server server = _scaffoldServer;
            if (server is null)
                return;
            List<ModLinkScaffold.PlayerInfo> list = server.Players.ToList();
            // 成员列表只认「大厅协议登记过的人」。
            // 之前把「只连上 overlay、没走大厅协议」的节点也并进列表，本想解决「房主看不到好友到没到」，
            // 结果反而对不上账：同一个 CE 玩家会同时出现两条——
            //   ① 协议登记条目（名字 chuowei、有 machine_id）
            //   ② EasyTier peer 条目（名字是 CE 客户端启动时随机生成的 hostname GUID，没有 machine_id）
            // 因为 CE / pcl-next 都是经 EasyTier 端口转发连进房主服务的，房主看到的 TCP 来源永远是
            // 127.0.0.1，没法用 IP 把两条合成一条。现在网络层节点只做计数与诊断，不再冒充成员。
            int remoteNetworkNodes = (nodes ?? Array.Empty<ModLinkEasyTier.PeerNode>())
                .Count(n => !n.IsLocal && !string.IsNullOrEmpty(n.Ip));
            NetworkNodeCount = remoteNetworkNodes;
            // 协议成员的延迟拿不到 peer 表（来源是回环），改用加入者随状态自报的「到房主往返」
            foreach (ModLinkScaffold.PlayerInfo player in list)
            {
                if (player.IsHost || player.PingMs >= 0)
                    continue;
                ModLinkScaffold.MemberState state = server.GetMemberState(player.MachineId);
                if (state is { IsFresh: true } && state.HostPing >= 0)
                    player.PingMs = state.HostPing;
            }
            // 诊断：网络层到底看到了几个远端节点，便于排查「协议没握手但人已上线」的情况。
            Logger.Info($"联机：房间成员 {list.Count} 人（协议登记 {server.Players.Count}，网络层远端节点 {remoteNetworkNodes}"
                + (LinkPathSummary.Length > 0 ? "，" + LinkPathSummary : "") + "）");
            foreach (ModLinkScaffold.PlayerInfo entry in list)
                Logger.Info($"联机：成员条目 {entry.Name}｜机器 {entry.MachineId}｜类型 {entry.Kind}｜地址 {entry.RemoteIp}");
            _players = SortPlayers(list);
        }

        private static void RefreshJoinerPlayers()
        {
            ModLinkScaffold.Client client = _scaffoldClient;
            if (client is null || client.LastPlayers is null)
                return;
            List<ModLinkScaffold.PlayerInfo> list = ModLinkScaffold.ToPlayers(client.LastPlayers);
            int ping = client.HostPingMs;
            foreach (ModLinkScaffold.PlayerInfo player in list)
            {
                if (player.IsHost && ping >= 0)
                    player.PingMs = ping;
            }
            _players = SortPlayers(list);
        }

        /// <summary>房间成员统一排序：房主在前，其余按名字排，避免每次刷新顺序乱跳。</summary>
        private static List<ModLinkScaffold.PlayerInfo> SortPlayers(IEnumerable<ModLinkScaffold.PlayerInfo> source)
        {
            return source
                .OrderByDescending(p => p.IsHost)
                .ThenBy(p => p.Name, StringComparer.CurrentCulture)
                .ToList();
        }

        /// <summary>被房主移出房间：直接退出联机并提示，不留半连接状态。</summary>
        private static void OnKickedByHost(string reason)
        {
            ModBase.RunInUi(() =>
            {
                try
                {
                    Leave();
                    StatusText = string.IsNullOrWhiteSpace(reason) ? "你已被房主移出该房间" : reason;
                    RaiseChanged();
                    ModMain.Hint(StatusText, ModMain.HintType.Red);
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "联机：处理被移出房间失败");
                }
            });
        }

        private static void StopScaffold()
        {
            ModLinkScaffold.Server server = _scaffoldServer;
            _scaffoldServer = null;
            _lastPack = null;
            lock (_packForwardPorts) _packForwardPorts.Clear();
            if (server is not null)
            {
                try { server.Dispose(); } catch { /* 忽略 */ }
            }
            ModLinkScaffold.Client client = _scaffoldClient;
            _scaffoldClient = null;
            if (client is not null)
            {
                try { client.Dispose(); } catch { /* 忽略 */ }
            }
        }

        /// <summary>联机大厅里显示给对方的玩家名（沿用「显示名」设置）。</summary>
        private static string GetDisplayName()
        {
            string custom = (Settings.Get<string>("LinkUsername") ?? "").Trim();
            if (!string.IsNullOrEmpty(custom))
                return custom;
            return "pcl-next-" + ModLinkScaffold.GetMachineId();
        }

        /// <summary>从「直连地址」（可带 tcp:// 前缀）里取端口，取不到返回 0。</summary>
        private static ushort GetDirectPort()
        {
            string direct = _directPeer ?? "";
            int scheme = direct.IndexOf("://", StringComparison.Ordinal);
            if (scheme >= 0)
                direct = direct.Substring(scheme + 3);
            int colon = direct.LastIndexOf(':');
            if (colon <= 0)
                return 0;
            return ushort.TryParse(direct.Substring(colon + 1), out ushort port) ? port : (ushort)0;
        }

        internal static List<string> BuildBaseArguments(LobbyTarget target, int rpcPort, int listenPort)
        {
            List<string> args = new List<string>
            {
                "--no-tun",
                "--network-name", target.FullNetworkName,
                "--network-secret", target.NetworkSecret,
                // 固定本机识别码（与协议 machine_id 同源）：上游 CE 也传 --machine-id，
                // 不传时每次启动随机生成，跨轮次加入会被当成另一台新机器，成员档案留痕混乱
                "--machine-id", ModLinkScaffold.GetMachineId(),
                // 绝不能传 --relay-network-whitelist：它会把公共中继节点（网络名不是本房间名）
                // 全部挡掉，导致房主自己连不上任何中继、只存在于别的节点的「不可达 host 条目」里，
                // 对方（CE / pcl-next 加入侧）表现为 TCP 当地已连上、远端腿建不起来被强行关闭。
                // 实测（2.6.4）：带这个参数时房主所有中继 2 秒超时；去掉后 peer 立刻出现、端口转发通。
                // 房间隔离靠 --private-mode + network-name/secret，不需要这条白名单。
                // 连接对等节点时优先使用的传输协议（联机设置 → 协议偏好）
                "--default-protocol", Settings.Get<int>("LinkProtocolPreference") >= 1 ? "udp" : "tcp",
                // 显式只监听 tcp/udp：直接给端口号会让 EasyTier 顺带占用 +1/+2/+3 端口，容易撞车
                "--listeners", "tcp://0.0.0.0:" + listenPort,
                "--listeners", "udp://0.0.0.0:" + listenPort,
                "--rpc-portal", "127.0.0.1:" + rpcPort,
                "--private-mode", "true"
            };
            // 加密与压缩必须与对等节点一致，否则握手直接失败：由大厅档案决定
            if (target.SecureMode)
            {
                // Noise 握手 + 节点间独立协商密钥：中继/共享节点也看不到明文，且会话密钥会轮换。
                // 必须双方一致，所以是否开启由邀请码尾段的 S 决定，而不是看本机设置。
                args.Add("--secure-mode");
                args.Add("true");
            }
            if (!string.IsNullOrEmpty(target.EncryptionAlgorithm))
            {
                args.Add("--encryption-algorithm");
                args.Add(target.EncryptionAlgorithm);
            }
            if (!string.IsNullOrEmpty(target.Compression))
            {
                args.Add("--compression");
                args.Add(target.Compression);
            }
            // 数据面加速：所有大厅一律启用（不再只在互通目标 CompatFlags 时才加）。
            // --multi-thread：多线程运行时；--enable-quic-proxy / --enable-kcp-proxy：把虚拟网内的 TCP 流
            // 转成 QUIC（BBR）/ KCP 走 UDP，丢包链路上延迟与吞吐都明显好于 TCP-over-TCP（队头阻塞）。
            // EasyTier 保证版本兼容：对端没开或不支持代理时会自动回退普通 TCP，不影响新旧版本与其它启动器互通。
            args.Add("--multi-thread");
            args.Add("--enable-quic-proxy");
            args.Add("--enable-kcp-proxy");
            // 兼容其它启动器时补上对方固定的数据流开关
            if (target.CompatFlags)
            {
                // PCL2-CE 的 Scaffolding 大厅走 no-tun + 端口白名单 + 端口转发，
                // 不用用户态协议栈；加了 --use-smoltcp 反而会让 127.0.0.1 的转发建不起来
                if (target.Kind != LobbyKind.PclCeScaffold)
                    args.Add("--use-smoltcp");
            }
            // Scaffolding 大厅只走 P2P 数据通道（与对方一致）
            if (target.Kind == LobbyKind.PclCeScaffold)
                args.Add("--p2p-only");
            if (Settings.Get<int>("LinkLatencyMode") == 1)
                args.Add("--latency-first");
            // 联机设置：允许系统打洞 / 启用 IPv6（不勾选时才加对应的禁用开关）
            // 注意参数名是 --disable-sym-hole-punching（对称 NAT 生日攻击打洞）：
            // 曾拼成 --disable-sys-hole-punching，EasyTier 2.6.4 直接以退出码 2 结束，联机模块整个起不来。
            if (!Settings.Get<bool>("LinkTryPunchSym"))
                args.Add("--disable-sym-hole-punching");
            if (!Settings.Get<bool>("LinkEnableIPv6"))
                args.Add("--disable-ipv6");
            string direct = _directPeer;
            if (!string.IsNullOrWhiteSpace(direct))
            {
                if (!direct.Contains("://"))
                    direct = "tcp://" + direct;
                args.Add("-p");
                args.Add(direct);
            }
            foreach (string peer in ModLinkEasyTier.FilterSupportedPeers(GetPeers()))
            {
                args.Add("-p");
                args.Add(peer);
            }
            return args;
        }

        /// <summary>
        /// 联机节点显示名：优先用设置里的「显示名」，留空则按角色 + 本机标识生成。
        /// </summary>
        private static string GetHostname(string role)
        {
            string custom = (Settings.Get<string>("LinkUsername") ?? "").Trim();
            if (!string.IsNullOrEmpty(custom))
                return custom.Length > 63 ? custom.Substring(0, 63) : custom;
            return role + "-" + ModLinkScaffold.GetMachineId().GetStableHashCode().ToString("X").TrimStart('-');
        }

        private static string GetLanAddress()
        {
            try
            {
                foreach (System.Net.NetworkInformation.NetworkInterface nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up)
                        continue;
                    if (nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback)
                        continue;
                    foreach (System.Net.NetworkInformation.UnicastIPAddressInformation address in nic.GetIPProperties().UnicastAddresses)
                    {
                        if (address.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork)
                            continue;
                        if (address.Address.ToString().StartsWith("127.") || address.Address.ToString().StartsWith("169.254."))
                            continue;
                        return address.Address.ToString();
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "获取本机局域网地址失败");
            }
            return "127.0.0.1";
        }

        private static IEnumerable<string> GetPeers()
        {
            string custom = Settings.Get<string>("LinkCustomPeer");
            if (!string.IsNullOrWhiteSpace(custom))
            {
                List<string> list = custom
                    .Split(new[] { ',', '，', ';', '；', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => p.Trim())
                    .Where(p => p.Length > 0)
                    .ToList();
                if (list.Count > 0)
                    return list;
            }
            // 节点池选择：0 自动合并（社区 + 互通），1 仅社区，2 仅互通（CE 默认池）。
            // 自定义节点填了就完全覆盖内置池（沿用旧口径）。
            switch (Settings.Get<int>("LinkPeerPool"))
            {
                case 1: return ModLinkEasyTier.PublicPeers;
                case 2: return ModLinkEasyTier.CePublicPeers;
                default: return ModLinkEasyTier.PublicPeers.Concat(ModLinkEasyTier.CePublicPeers);
            }
        }

        private static async Task<bool> WaitAsync(Func<Task<bool>> probe, int timeoutSeconds, CancellationToken ct)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(timeoutSeconds);
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (await probe().ConfigureAwait(false))
                        return true;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // 单次探测失败不算整体失败，继续等
                }
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
            return false;
        }

        private static string SimplifyError(Exception ex)
        {
            string message = ex.Message;
            if (message.Contains("下载"))
                return message + "（可稍后重试，或检查网络能否访问 GitHub）";
            return message;
        }

        private static void SetStatus(string text)
        {
            StatusText = text;
            if (CurrentStage == Stage.Preparing && text.Contains("联机模块"))
                CurrentStage = Stage.Preparing;
            RaiseChanged();
        }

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
