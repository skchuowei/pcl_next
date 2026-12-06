using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MeloongCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PCL
{

    /// <summary>
    /// PCL2-CE 的 Scaffolding 数据交换协议（压缩包内部的私有协议，格式按对方实现对齐）。
    /// <para>
    /// 帧格式：
    /// 请求 = [1 字节类型长度][类型 ASCII][4 字节大端正文长度][正文]；
    /// 应答 = [1 字节状态][4 字节大端正文长度][正文]，状态 0 为成功、32 为参数错误。
    /// </para>
    /// <para>
    /// 房主跑 <see cref="Server"/>（监听 127.0.0.1，由 EasyTier 端口白名单把对方流量转进来），
    /// 加入者跑 <see cref="Client"/>，靠 <c>c:server_port</c> 拿到房主真实的 MC 端口。
    /// 这里只对齐字符串与字节格式，不复制对方源码，也不接触对方账号体系。
    /// </para>
    /// </summary>
    public static class ModLinkScaffold
    {

        #region 常量

        /// <summary>房主 EasyTier 主机名前缀（对方靠它识别房主，后缀是 Scaffolding 端口）。</summary>
        public const string HostnamePrefix = ModLinkInterop.ScaffoldHostnamePrefix;

        /// <summary>pcl-next 自研大厅房主的主机名前缀（与 PCL2-CE 区分，避免加入者认错）。</summary>
        public const string PclNextHostnamePrefix = ModLinkInterop.PclNextHostnamePrefix;

        public const string TypePing = "c:ping";
        public const string TypeProtocols = "c:protocols";
        public const string TypeServerPort = "c:server_port";
        public const string TypePlayerPing = "c:player_ping";
        public const string TypePlayerList = "c:player_profiles_list";
        /// <summary>请求网关凭据（pcl-next 私有扩展；房主没启用网关时回 32）。</summary>
        public const string TypeGate = "c:gate";

        /// <summary>
        /// pcl-next 扩展：查询房主当前游戏槽位（端口 / 实例 / 版本 / 是否在运行）。
        /// 对方（PCL2-CE）不认识这个类型会按 32 拒绝，不影响既有互通。
        /// </summary>
        public const string TypeGameInfo = "c:game_info";

        /// <summary>
        /// pcl-next 扩展：查询房主是否已把「联机导入包」放出来（只给元信息，不给文件本体）。
        /// 包本体由房主侧的只读直传通道一次性提供，房主不参与逐文件传输。
        /// </summary>
        public const string TypePackage = "c:package";

        /// <summary>
        /// pcl-next 扩展：成员把自己的进服结果（成功 / 失败原因 + 报错分析结论）回报给房主。
        /// 房主不主动查询，只在收到后展示，因此不参与成员端的任何阻塞流程。
        /// </summary>
        public const string TypeJoinReport = "c:join_report";
        /// <summary>
        /// 成员端上报的本机联机状态（游戏是否在跑 / 有没有联机实例 / 联机包同步到哪一步）。
        /// 加入侧每 5 秒随心跳发一次；房主不认识此类型的旧版本会回 32，加入侧静默忽略。
        /// </summary>
        public const string TypeMemberState = "c:member_state";

        private const byte StatusOk = 0;
        private const byte StatusBadRequest = 32;
        /// <summary>失败状态：正文是给客户端看的错误文本（对方 Reader 也按这个口径取正文）。</summary>
        private const byte StatusError = 255;
        /// <summary>被房主移出房间时的错误文本前缀（pcl-next 加入端凭它自动退出）。</summary>
        public const string KickedMarker = "KICKED";
        private const int MaxTypeLength = 128;
        private const int MaxBodyLength = 65536;

        private static readonly string[] SupportedProtocols =
        {
            TypePing, TypeProtocols, TypeServerPort, TypePlayerPing, TypePlayerList
        };

        #endregion

        #region 帧读写

        /// <summary>写一帧请求。</summary>
        private static void WriteRequest(Stream stream, string type, byte[] body)
        {
            body ??= Array.Empty<byte>();
            byte[] typeBytes = Encoding.ASCII.GetBytes(type);
            if (typeBytes.Length == 0 || typeBytes.Length > byte.MaxValue)
                throw new ArgumentException("请求类型长度不合法");
            byte[] header = new byte[1 + typeBytes.Length + 4];
            header[0] = (byte)typeBytes.Length;
            Buffer.BlockCopy(typeBytes, 0, header, 1, typeBytes.Length);
            WriteBigEndian(header, 1 + typeBytes.Length, body.Length);
            stream.Write(header, 0, header.Length);
            if (body.Length > 0)
                stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        /// <summary>读一帧请求（服务端用）。返回 null 表示连接已正常结束。</summary>
        private static (string Type, byte[] Body)? ReadRequest(Stream stream)
        {
            byte[] typeLengthBuffer = new byte[1];
            if (!ReadExact(stream, typeLengthBuffer))
                return null;
            int typeLength = typeLengthBuffer[0];
            if (typeLength == 0 || typeLength > MaxTypeLength)
                throw new InvalidDataException("帧类型长度不合法：" + typeLength);
            byte[] typeBuffer = new byte[typeLength];
            if (!ReadExact(stream, typeBuffer))
                return null;
            byte[] lengthBuffer = new byte[4];
            if (!ReadExact(stream, lengthBuffer))
                return null;
            int bodyLength = ReadBigEndian(lengthBuffer, 0);
            if (bodyLength < 0 || bodyLength > MaxBodyLength)
                throw new InvalidDataException("帧正文长度不合法：" + bodyLength);
            byte[] body = new byte[bodyLength];
            if (bodyLength > 0 && !ReadExact(stream, body))
                return null;
            return (Encoding.ASCII.GetString(typeBuffer), body);
        }

        /// <summary>写一帧应答。</summary>
        private static void WriteResponse(Stream stream, byte status, byte[] body)
        {
            body ??= Array.Empty<byte>();
            byte[] header = new byte[5];
            header[0] = status;
            WriteBigEndian(header, 1, body.Length);
            stream.Write(header, 0, header.Length);
            if (body.Length > 0)
                stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        /// <summary>读一帧应答（返回 (状态, 正文)）。</summary>
        private static (byte Status, byte[] Body) ReadResponse(Stream stream)
        {
            byte[] header = new byte[5];
            if (!ReadExact(stream, header))
                throw new IOException("连接已被关闭");
            int bodyLength = ReadBigEndian(header, 1);
            if (bodyLength < 0 || bodyLength > MaxBodyLength)
                throw new InvalidDataException("应答正文长度不合法：" + bodyLength);
            byte[] body = new byte[bodyLength];
            if (bodyLength > 0 && !ReadExact(stream, body))
                throw new IOException("连接已被关闭");
            return (header[0], body);
        }

        private static bool ReadExact(Stream stream, byte[] buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = stream.Read(buffer, offset, buffer.Length - offset);
                if (read <= 0)
                    return false;
                offset += read;
            }
            return true;
        }

        private static void WriteBigEndian(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)(value >> 24);
            buffer[offset + 1] = (byte)(value >> 16);
            buffer[offset + 2] = (byte)(value >> 8);
            buffer[offset + 3] = (byte)value;
        }

        private static int ReadBigEndian(byte[] buffer, int offset)
        {
            return (buffer[offset] << 24) | (buffer[offset + 1] << 16) | (buffer[offset + 2] << 8) | buffer[offset + 3];
        }

        #endregion

        #region 玩家档案

        /// <summary>构造一份玩家档案（字段名与对方一致：name / machine_id / vendor / kind）。</summary>
        public static JObject BuildProfile(string name, string machineId, string vendor, string kind)
        {
            JObject profile = new JObject
            {
                ["name"] = name ?? "",
                ["machine_id"] = machineId ?? "",
                ["vendor"] = vendor ?? ""
            };
            if (!string.IsNullOrEmpty(kind))
                profile["kind"] = kind;
            return profile;
        }

        /// <summary>本启动器在联机大厅里的身份：名字 + 识别码 + 署名。</summary>
        public static string DefaultVendor => "pcl-next " + ModBase.VersionBaseName + ", EasyTier " + ModLinkEasyTier.Version;

        /// <summary>本机在联机大厅里的机器识别码（踢人、去重都靠它）。</summary>
        public static string GetMachineId()
        {
            string id;
            try
            {
                id = ModBase.Identify;
            }
            catch
            {
                id = "";
            }

            // 上游 Account 侧的 Identify 在本构建里还是桩，固定返回 0000-0000-0000-0000；
            // 直接拿它当机器码会让所有人撞成同一个 ID（踢人、去重全失效），所以落盘自造一个。
            if (string.IsNullOrWhiteSpace(id) || id.Replace("-", "").Trim('0').Length == 0) id = LoadOrCreateLocalMachineId();
            return string.IsNullOrWhiteSpace(id) ? "pcl-next-unknown" : id;
        }

        /// <summary>持久化的本机识别码：首取生成、之后复用，形如 ABCD-EFGH-JKLM-NPQR。</summary>
        private static string LoadOrCreateLocalMachineId()
        {
            const string Chars = "0123456789ABCDEFGHJKMNPQRSTUVWXYZ";
            string file = Paths.AppDataThenName + @"Link\machine-id";
            try
            {
                if (File.Exists(file))
                {
                    string cached = File.ReadAllText(file).Trim();
                    if (!string.IsNullOrEmpty(cached) && cached.Replace("-", "").Trim('0').Length > 0) return cached;
                }
            }
            catch
            {
                // 读不出来就当场造一个，不因为缓存文件坏了把整个建房流程卡死
            }

            var raw = new byte[16];
            try
            {
                using var rng = RandomNumberGenerator.Create();
                rng.GetBytes(raw);
            }
            catch
            {
                for (int i = 0; i < raw.Length; i++) raw[i] = (byte)(i * 37 + 11);
            }

            var mid = new StringBuilder(19);
            for (int i = 0; i < 16; i++)
            {
                if (i > 0 && i % 4 == 0) mid.Append('-');
                mid.Append(Chars[raw[i] % Chars.Length]);
            }

            string id = mid.ToString();
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file));
                File.WriteAllText(file, id);
            }
            catch
            {
                // 存不下就只在本进程内有效，不影响建房
            }
            return id;
        }

        /// <summary>大厅里的一名成员（协议档案 + 本地观测到的远端地址与延迟）。</summary>
        public sealed class PlayerInfo
        {
            public string Name { get; init; } = "";
            public string MachineId { get; init; } = "";
            public string Vendor { get; init; } = "";
            /// <summary>HOST / GUEST（与对方枚举一致）。</summary>
            public string Kind { get; init; } = "";
            /// <summary>房主侧观测到的远端 overlay 地址，用于匹配 EasyTier 延迟表；加入侧为空。</summary>
            public string RemoteIp { get; set; } = "";
            /// <summary>延迟（毫秒）；-1 表示暂时拿不到。</summary>
            public int PingMs { get; set; } = -1;

            /// <summary>该成员上报的本机联机状态；对方没上报（旧版 / CE）时为 null。</summary>
            public MemberState State { get; set; }

            public bool IsHost => Kind.Equals("HOST", StringComparison.OrdinalIgnoreCase);

            /// <summary>转成协议里的玩家档案（字段名与对方一致，额外的 ip / ping / 状态字段对方会忽略）。</summary>
            public JObject ToJson()
            {
                JObject profile = BuildProfile(Name, MachineId, Vendor, Kind);
                if (!string.IsNullOrEmpty(RemoteIp))
                    profile["ip"] = RemoteIp;
                if (PingMs >= 0)
                    profile["ping"] = PingMs;
                if (State is not null)
                    MemberState.Write(profile, State);
                return profile;
            }
        }

        /// <summary>
        /// 成员端的联机状态快照。协议字段挂在玩家档案上（<c>c:member_state</c> 上报，
        /// 房主并进 <c>c:player_profiles_list</c> 下发），这样房间里任何一端都能看到彼此的状态。
        /// </summary>
        public sealed class MemberState
        {
            public string MachineId { get; init; } = "";
            public string Name { get; init; } = "";
            /// <summary>本机游戏是否正在运行（有进程）。</summary>
            public bool GameRunning { get; set; }
            /// <summary>本机实际启动的实例名。</summary>
            public string GameInstance { get; set; } = "";
            /// <summary>本机实际启动的版本文案。</summary>
            public string GameVersion { get; set; } = "";
            /// <summary>本机游戏当前监听的局域网端口；0 表示还没开局域网。</summary>
            public int GamePort { get; set; }
            /// <summary>本机是否已经有联机实例（联机实例根下装过一个）。</summary>
            public bool HasLinkInstance { get; set; }
            /// <summary>本机联机实例名（有多个时取最新装的那个）。</summary>
            public string LinkInstanceName { get; set; } = "";
            /// <summary>联机包同步状态文案（未开始 / 下载中 / 已导入 …）。</summary>
            public string PackState { get; set; } = "";
            /// <summary>联机包同步进度（0-100）；-1 表示没有进行中的传输。</summary>
            public int PackPercent { get; set; } = -1;
            /// <summary>本机联机包大小（字节）；0 表示没有。</summary>
            public long PackSize { get; set; }
            /// <summary>
            /// 加入者自己量到的「本机 → 房主」往返毫秒数；-1 表示没量到。
            /// <para>
            /// 房主侧拿不到加入者的 overlay IP：CE / pcl-next 都是经 EasyTier 端口转发连进来的，
            /// 房主看到的 TCP 来源永远是自己回环地址，靠 IP 对不上 peer 延迟表。
            /// 所以延迟必须由加入者自己测（心跳里 <c>c:ping</c> 的往返），再随状态一起上报。
            /// </para>
            /// </summary>
            public int HostPing { get; set; } = -1;
            /// <summary>上报时刻（本地时间）；<see cref="DateTime.MinValue"/> 表示没收到过。</summary>
            public DateTime Time { get; set; } = DateTime.MinValue;

            /// <summary>是否收到过状态。</summary>
            public bool IsKnown => Time != DateTime.MinValue;
            /// <summary>状态是否还算新鲜（20 秒内有上报）。</summary>
            public bool IsFresh => IsKnown && (DateTime.Now - Time).TotalSeconds <= 20;

            public JObject ToJson()
            {
                JObject json = new JObject();
                Write(json, this);
                return json;
            }

            public static void Write(JObject json, MemberState state)
            {
                if (json is null || state is null)
                    return;
                if (!string.IsNullOrEmpty(state.MachineId))
                    json["machine_id"] = state.MachineId;
                if (!string.IsNullOrEmpty(state.Name))
                    json["name"] = state.Name;
                json["game_running"] = state.GameRunning;
                json["instance"] = state.GameInstance;
                json["version"] = state.GameVersion;
                json["game_port"] = state.GamePort;
                json["has_instance"] = state.HasLinkInstance;
                json["instance_name"] = state.LinkInstanceName;
                json["pack_state"] = state.PackState;
                json["pack_percent"] = state.PackPercent;
                json["pack_size"] = state.PackSize;
                json["host_ping"] = state.HostPing;
                json["state_at"] = state.Time == DateTime.MinValue ? "" : state.Time.ToString("O");
            }

            /// <summary>从玩家档案里读状态字段；一个都没有（CE / 旧版）时返回 null。</summary>
            public static MemberState FromJson(JObject profile)
            {
                if (profile is null || profile["game_running"] is null && profile["pack_state"] is null &&
                    profile["has_instance"] is null && profile["host_ping"] is null)
                    return null;
                return new MemberState
                {
                    MachineId = profile["machine_id"]?.ToString() ?? "",
                    Name = profile["name"]?.ToString() ?? "",
                    GameRunning = (bool?)profile["game_running"] ?? false,
                    GameInstance = profile["instance"]?.ToString() ?? "",
                    GameVersion = profile["version"]?.ToString() ?? "",
                    GamePort = (int?)profile["game_port"] ?? 0,
                    HasLinkInstance = (bool?)profile["has_instance"] ?? false,
                    LinkInstanceName = profile["instance_name"]?.ToString() ?? "",
                    PackState = profile["pack_state"]?.ToString() ?? "",
                    PackPercent = (int?)profile["pack_percent"] ?? -1,
                    PackSize = (long?)profile["pack_size"] ?? 0,
                    HostPing = (int?)profile["host_ping"] ?? -1,
                    Time = DateTime.TryParse(profile["state_at"]?.ToString() ?? "", out DateTime at)
                        ? at
                        : DateTime.MinValue
                };
            }
        }

        /// <summary>把协议里的玩家档案数组转成 <see cref="PlayerInfo"/> 列表。</summary>
        public static List<PlayerInfo> ToPlayers(JArray array)
        {
            if (array is null)
                return new List<PlayerInfo>();
            List<PlayerInfo> list = new List<PlayerInfo>();
            foreach (JToken item in array)
            {
                if (item is not JObject profile)
                    continue;
                PlayerInfo info = new PlayerInfo
                {
                    Name = profile["name"]?.ToString() ?? "",
                    MachineId = profile["machine_id"]?.ToString() ?? "",
                    Vendor = profile["vendor"]?.ToString() ?? "",
                    Kind = profile["kind"]?.ToString() ?? "",
                    RemoteIp = profile["ip"]?.ToString() ?? "",
                    PingMs = ParsePingMs(profile["ping"]),
                    State = MemberState.FromJson(profile)
                };
                list.Add(info);
            }
            return list;
        }

        /// <summary>解析档案里的 ping 字段；缺失或格式不对按「拿不到」处理。</summary>
        private static int ParsePingMs(JToken token)
        {
            if (token is null)
                return -1;
            try
            {
                return (int)Math.Round(token.ToObject<double>());
            }
            catch
            {
                return -1;
            }
        }

        /// <summary>
        /// 成员回报给房主的「进服结果」。成功只表示那条 loopback 连接建立了；
        /// 失败带上后台分析器给出的类别、结论与日志摘录，房主据此决定是等、是重开、还是让成员重装实例。
        /// </summary>
        public sealed class JoinReport
        {
            public string MachineId { get; init; } = "";
            public string Name { get; init; } = "";
            /// <summary>ok / failed。</summary>
            public string State { get; init; } = "";
            /// <summary>分析类别（port-closed / timeout / mod-mismatch …）。</summary>
            public string Category { get; init; } = "";
            /// <summary>一句话结论。</summary>
            public string Reason { get; init; } = "";
            /// <summary>处理建议。</summary>
            public string Suggestion { get; init; } = "";
            /// <summary>日志摘录（最多二千多字，房主可在详情里看）。</summary>
            public string Evidence { get; init; } = "";
            public DateTime Time { get; init; } = DateTime.Now;

            public bool IsOk => State.Equals("ok", StringComparison.OrdinalIgnoreCase);

            /// <summary>给成员列表行用的一行文案。</summary>
            public string ToLine()
            {
                if (IsOk)
                    return "已进服";
                string text = "进服失败：" + (string.IsNullOrEmpty(Reason) ? "未知原因" : Reason);
                if (!string.IsNullOrEmpty(Suggestion))
                    text += "（" + Suggestion + "）";
                return text;
            }
        }

        #endregion

        #region 房主侧服务

        /// <summary>
        /// 房主侧的 Scaffolding 服务：监听回环地址，回应对方的端口查询与心跳。
        /// </summary>
        public sealed class Server : IDisposable
        {
            private readonly TcpListener _listener;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private readonly Dictionary<string, PlayerInfo> _players = new Dictionary<string, PlayerInfo>();
            /// <summary>被房主移出房间的机器识别码；它们的心跳一律回 255。</summary>
            private readonly HashSet<string> _kicked = new HashSet<string>();
            private readonly object _playersLock = new object();
            /// <summary>各成员最近一次心跳时间（UTC）；超时未心跳的成员按离线剔除。</summary>
            private readonly Dictionary<string, DateTime> _lastSeen = new Dictionary<string, DateTime>();
            /// <summary>成员心跳超时阈值：与上游 ScaffoldingServer 一致，10 秒没心跳就视为离线。</summary>
            private static readonly TimeSpan PlayerTimeout = TimeSpan.FromSeconds(10);
            /// <summary>离线成员的清扫周期。</summary>
            private static readonly TimeSpan CleanupInterval = TimeSpan.FromSeconds(5);
            /// <summary>
            /// 房主当前发布给成员的 MC 端口。运行期可改：房主换游戏实例 / 重开世界后端口会变，
            /// <c>c:server_port</c> 始终返回最新值。
            /// </summary>
            private volatile int _mcPort;
            /// <summary>
            /// 对外通告的「大厅端口」：PCL2-CE 的加入者在连上大厅那一刻只问一次 MC 端口，
            /// 之后不会再问，所以把真实开局域网端口直接给它，房主换世界 / 重开服就会失联。
            /// 非 0 时这里改成一个固定端口，由本地转发器转到当前 <see cref="_mcPort"/>，
            /// 成员侧拿到的端口永远不变；0 表示直接把 <see cref="_mcPort"/> 回报给加入者。
            /// </summary>
            private readonly int _announcePort;
            /// <summary>大厅端口转发器（仅 <see cref="_announcePort"/> 非 0 时存在）。</summary>
            private TcpListener _mcForward;
            private Task _mcForwardTask;
            /// <summary>当前游戏槽位的实例名 / 版本文案（仅 pcl-next 侧展示用）。</summary>
            private volatile string _gameInstance = "";
            private volatile string _gameVersion = "";
            /// <summary>联机导入包元信息；null 表示房主还没生成 / 还没放出来。</summary>
            private volatile LinkPackInfo _pack;
            /// <summary>成员进服结果（按机器识别码存最新一条）。</summary>
            private readonly Dictionary<string, JoinReport> _joinReports = new Dictionary<string, JoinReport>();
            /// <summary>成员上报的本机联机状态（按机器识别码存最新一条）。</summary>
            private readonly Dictionary<string, MemberState> _memberStates = new Dictionary<string, MemberState>();
            /// <summary>
            /// 房主已解散房间时的应答文案；null 表示房间正常。
            /// <para>
            /// 大厅协议是「客人轮询」的（pcl-next 与 PCL2-CE 都靠 5 秒一次 <c>c:player_ping</c>），
            /// 房主直接关监听/停联机模块的话，客人只会看到连接被关掉，界面上仍可能显示「正常延迟」，
            /// 根本读不到「房主解散了房间」。所以解散时先只打标记，让下一次心跳读到 255 + 这句话，
            /// 监听与联机模块由调用方过一个宽限窗口再拆（见 ModLinkSession.Leave 的宽限说明）。
            /// </para>
            /// </summary>
            private volatile string _roomClosedNotice;
            private Task _acceptTask;
            private bool _disposed;

            /// <summary>有玩家加入时的通知（参数是玩家名）。</summary>
            public event Action<string> PlayerJoined;

            /// <summary>收到成员进服结果时触发（房主侧界面刷新用）。</summary>
            public event Action<JoinReport> JoinReported;

            /// <summary>
            /// 准入网关（可选）。设置后 <c>c:gate</c> 会为已登记成员发放凭据，
            /// 踢人时同步撤销其凭据与在途隧道。
            /// </summary>
            public PCL.Core.Link.PclLinkGate.Host Gate { get; set; }

            public Server(int scaffoldPort, int mcPort, string hostName, int announcePort = 0)
            {
                _mcPort = mcPort;
                _announcePort = announcePort;
                string machineId = GetMachineId();
                lock (_playersLock)
                {
                    _players[machineId] = new PlayerInfo
                    {
                        Name = hostName,
                        MachineId = machineId,
                        Vendor = DefaultVendor,
                        Kind = "HOST"
                    };
                }
                _listener = new TcpListener(IPAddress.Loopback, scaffoldPort);
            }

            /// <summary>
            /// 登记/撤销联机导入包元信息（房主侧）。加入者据此判断「能不能下载」。
            /// </summary>
            public void SetPackInfo(LinkPackInfo info)
            {
                _pack = info;
                if (info is not null && info.Available)
                    Logger.Info($"联机：已放出联机包 {info.Name}（{info.Size / 1024d / 1024d:0.0} MB，端口 {info.Port}）");
            }

            /// <summary>
            /// 更新发布给成员的 MC 端口与游戏信息（房主开服 / 换实例 / 重开世界时调用）。
            /// 端口传 0 表示「房主当前没有开服」，成员侧查询会拿到 32 而不是旧端口。
            /// </summary>
            public void SetGameInfo(int mcPort, string instance, string version)
            {
                if (mcPort < 0 || mcPort > 65535)
                    throw new ArgumentOutOfRangeException(nameof(mcPort), "端口必须落在 0-65535");
                int oldPort = _mcPort;
                _mcPort = mcPort;
                _gameInstance = instance ?? "";
                _gameVersion = version ?? "";
                if (oldPort != mcPort)
                    Logger.Info($"联机：房主发布端口 {oldPort} → {mcPort}（{_gameInstance}）");
            }

            /// <summary>房主侧收到的成员进服结果（按机器识别码各留一条最新）。</summary>
            public IReadOnlyList<JoinReport> JoinReports
            {
                get
                {
                    lock (_playersLock)
                        return _joinReports.Values.Select(r => r).ToList();
                }
            }

            /// <summary>取指定成员的进服结果；没有回报时返回 null。</summary>
            public JoinReport GetJoinReport(string machineId)
            {
                if (string.IsNullOrEmpty(machineId))
                    return null;
                lock (_playersLock)
                    return _joinReports.TryGetValue(machineId, out JoinReport found) ? found : null;
            }

            /// <summary>
            /// 收下成员回报的进服结果。字段缺机器识别码就直接拒，避免报错挂到别人头上。
            /// </summary>
            private byte StoreJoinReport(byte[] body)
            {
                JObject json;
                try
                {
                    json = JObject.Parse(Encoding.UTF8.GetString(body));
                }
                catch (JsonException ex)
                {
                    Logger.Warn(ex, "联机：进服结果 JSON 解析失败");
                    return StatusBadRequest;
                }
                string machineId = json["machine_id"]?.ToString() ?? "";
                if (string.IsNullOrEmpty(machineId))
                    return StatusBadRequest;
                JoinReport report = new JoinReport
                {
                    MachineId = machineId,
                    Name = json["name"]?.ToString() ?? "",
                    State = json["state"]?.ToString() ?? "",
                    Category = json["category"]?.ToString() ?? "",
                    Reason = json["reason"]?.ToString() ?? "",
                    Suggestion = json["suggestion"]?.ToString() ?? "",
                    Evidence = json["evidence"]?.ToString() ?? "",
                    Time = DateTime.Now
                };
                lock (_playersLock)
                {
                    _joinReports[machineId] = report;
                }
                Logger.Info($"联机：成员进服结果 {report.Name}（{machineId}）：{report.ToLine()}");
                try { JoinReported?.Invoke(report); } catch { /* 忽略回调异常 */ }
                return StatusOk;
            }

            /// <summary>取指定成员上报的本机联机状态；没收到过时返回 null。</summary>
            public MemberState GetMemberState(string machineId)
            {
                if (string.IsNullOrEmpty(machineId))
                    return null;
                lock (_playersLock)
                    return _memberStates.TryGetValue(machineId, out MemberState found) ? found : null;
            }

            /// <summary>
            /// 收下成员上报的本机联机状态（<c>c:member_state</c>）。机器识别码缺失直接拒；
            /// 收下后并进玩家快照下发，房间里的每个人都能看到彼此的状态。
            /// </summary>
            private byte StoreMemberState(byte[] body)
            {
                JObject json;
                try
                {
                    json = JObject.Parse(Encoding.UTF8.GetString(body));
                }
                catch (JsonException ex)
                {
                    Logger.Warn(ex, "联机：成员状态 JSON 解析失败");
                    return StatusBadRequest;
                }
                string machineId = json["machine_id"]?.ToString() ?? "";
                if (string.IsNullOrEmpty(machineId))
                    return StatusBadRequest;
                MemberState state = MemberState.FromJson(json);
                if (state is null)
                    return StatusBadRequest;
                state.Time = DateTime.Now;
                lock (_playersLock)
                    _memberStates[machineId] = state;
                return StatusOk;
            }

            /// <summary>当前大厅成员快照（含房主自己）。</summary>
            public IReadOnlyList<PlayerInfo> Players
            {
                get
                {
                    lock (_playersLock)
                    {
                        return _players.Values.Select(p =>
                            {
                                PlayerInfo copy = new PlayerInfo
                                {
                                    Name = p.Name,
                                    MachineId = p.MachineId,
                                    Vendor = p.Vendor,
                                    Kind = p.Kind,
                                    RemoteIp = p.RemoteIp,
                                    PingMs = p.PingMs
                                };
                                if (!p.IsHost)
                                    copy.State = _memberStates.TryGetValue(p.MachineId, out MemberState state) ? state : null;
                                return copy;
                            }).ToList();
                    }
                }
            }

            /// <summary>
            /// 把该机器识别码移出大厅：从成员列表删掉，并让它后续心跳一律收到 255。
            /// 返回 false 表示这人本来就不在大厅里。
            /// </summary>
            public bool Kick(string machineId)
            {
                if (string.IsNullOrWhiteSpace(machineId))
                    return false;
                string name;
                lock (_playersLock)
                {
                    PlayerInfo player = _players.TryGetValue(machineId, out PlayerInfo found) ? found : null;
                    if (player is null || player.IsHost)
                        return false;
                    name = player.Name;
                    _players.Remove(machineId);
                    _lastSeen.Remove(machineId);
                    _kicked.Add(machineId);
                }
                Gate?.Revoke(machineId);
                Logger.Info("联机：房主把玩家移出房间（" + (string.IsNullOrEmpty(name) ? machineId : name) + "）");
                return true;
            }

            /// <summary>局域网大厅里当前的客人数（不含房主自己）。</summary>
            public int GuestCount
            {
                get
                {
                    lock (_playersLock)
                    {
                        int guests = 0;
                        foreach (PlayerInfo player in _players.Values)
                        {
                            if (!player.IsHost)
                                guests++;
                        }
                        return guests;
                    }
                }
            }

            /// <summary>
            /// 房主解散房间：把这件事写进协议应答，而不是让客人继续测到「正常延迟」。
            /// 标记后**所有**请求都回 255 + 这句话（含新连进来的客人），连接保持到宽限窗口结束。
            /// </summary>
            /// <param name="reason">给成员看的文案；留空时用默认文案。</param>
            public void NotifyRoomClosed(string reason)
            {
                int guests;
                lock (_playersLock)
                {
                    guests = 0;
                    List<string> leaving = new List<string>();
                    foreach (KeyValuePair<string, PlayerInfo> item in _players)
                    {
                        if (item.Value.IsHost)
                            continue;
                        guests++;
                        leaving.Add(item.Key);
                    }
                    foreach (string key in leaving)
                    {
                        _players.Remove(key);
                        _lastSeen.Remove(key);
                        _kicked.Add(key);
                    }
                }
                _roomClosedNotice = KickedMarker + " " +
                    (string.IsNullOrWhiteSpace(reason) ? "房主已关闭房间，房间已解散" : reason.Trim());
                Logger.Info($"联机：房间已解散，{guests} 名成员会在下一次心跳时收到通知");
            }

            /// <summary>地址文本是不是本机回环（经 EasyTier 转发进来的成员都是这个）。</summary>
            private static bool IsLoopbackText(string ip)
            {
                return ip.StartsWith("127.", StringComparison.Ordinal) || ip.Equals("::1", StringComparison.Ordinal);
            }

            /// <summary>按远端 IP 把 EasyTier 的延迟表灌进成员档案（拿不到的保持 -1）。</summary>
            public void ApplyLatency(IReadOnlyDictionary<string, int> byIp)
            {
                if (byIp is null || byIp.Count == 0)
                    return;
                lock (_playersLock)
                {
                    foreach (PlayerInfo player in _players.Values)
                    {
                        // 经 EasyTier 端口转发进来的成员，RemoteIp 是房主自己的回环地址，
                        // 永远对不上 peer 延迟表；这类成员改用其状态里自报的 host_ping，这里别覆盖成 -1。
                        if (player.IsHost || string.IsNullOrEmpty(player.RemoteIp) || IsLoopbackText(player.RemoteIp))
                            continue;
                        player.PingMs = byIp.TryGetValue(player.RemoteIp, out int ping) ? ping : -1;
                    }
                }
            }

            /// <summary>启动监听；端口被占用等异常会抛出。</summary>
            public void Start()
            {
                _listener.Start();
                _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
                _ = Task.Run(() => SweepTimedOutPlayersAsync(_cts.Token), CancellationToken.None);
                Logger.Info($"联机：Scaffolding 服务已监听 127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
                StartAnnounceForward();
            }

            /// <summary>
            /// 起「大厅端口 → 当前 MC 端口」的本地转发器。只对通告固定端口的房主（CE 互通）启用：
            /// 端口在 overlay 上由 EasyTier 白名单放行，这里承接从 127.0.0.1:通告端口 进来的连接，
            /// 再按 <see cref="_mcPort"/> 的最新值转到房主真正开的局域网端口。
            /// 还没开服时直接断开，成员侧表现为「连不上服务器」，不会连错到别的进程。
            /// </summary>
            private void StartAnnounceForward()
            {
                if (_announcePort <= 0 || _announcePort > 65535)
                    return;
                try
                {
                    _mcForward = new TcpListener(IPAddress.Loopback, _announcePort);
                    _mcForward.Start();
                    _mcForwardTask = Task.Run(() => AnnounceForwardLoopAsync(_cts.Token), CancellationToken.None);
                    Logger.Info($"联机：大厅端口 127.0.0.1:{_announcePort} 已监听（转发到当前 MC 端口）");
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, $"联机：大厅端口 {_announcePort} 监听失败，成员将拿不到 MC 端口");
                    try { _mcForward?.Stop(); } catch { /* 忽略 */ }
                    _mcForward = null;
                }
            }

            private async Task AnnounceForwardLoopAsync(CancellationToken ct)
            {
                while (!ct.IsCancellationRequested)
                {
                    TcpClient inbound;
                    try
                    {
                        inbound = await _mcForward.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (ct.IsCancellationRequested)
                            break;
                        Logger.Warn(ex, "联机：大厅端口接收连接失败");
                        continue;
                    }
                    _ = Task.Run(() => ForwardToGameAsync(inbound, ct), CancellationToken.None);
                }
            }

            private async Task ForwardToGameAsync(TcpClient inbound, CancellationToken ct)
            {
                using (inbound)
                {
                    int port = _mcPort;
                    if (port <= 0 || port > 65535)
                    {
                        // 房主还没开局域网：立刻断开，避免成员一直等
                        return;
                    }
                    using TcpClient outbound = new TcpClient();
                    try
                    {
                        await outbound.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, $"联机：大厅端口转发到 MC 端口 {port} 失败");
                        return;
                    }
                    NetworkStream a = inbound.GetStream();
                    NetworkStream b = outbound.GetStream();
                    try
                    {
                        await Task.WhenAll(
                            PumpAsync(a, b, ct),
                            PumpAsync(b, a, ct)).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        // 对方关服 / 掉线都会走到这里，属正常收尾
                    }
                }
            }

            private static async Task PumpAsync(NetworkStream from, NetworkStream to, CancellationToken ct)
            {
                byte[] buffer = new byte[8192];
                while (!ct.IsCancellationRequested)
                {
                    int read = await from.ReadAsync(buffer, ct).ConfigureAwait(false);
                    if (read <= 0)
                        break;
                    await to.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    await to.FlushAsync(ct).ConfigureAwait(false);
                }
            }

            private async Task AcceptLoopAsync(CancellationToken ct)
            {
                while (!ct.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        if (ct.IsCancellationRequested)
                            break;
                        Logger.Warn(ex, "联机：Scaffolding 接收连接失败");
                        continue;
                    }
                    _ = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
                }
            }

            /// <summary>周期性剔除超时未心跳的成员：对方进程崩溃 / 断网后不会主动告别，
            /// 留着它只会让房主成员列表一直显示一个已经不在的人。</summary>
            private async Task SweepTimedOutPlayersAsync(CancellationToken ct)
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(CleanupInterval, ct).ConfigureAwait(false);
                        List<string> timedOut = new List<string>();
                        DateTime now = DateTime.UtcNow;
                        lock (_playersLock)
                        {
                            foreach (KeyValuePair<string, DateTime> seen in _lastSeen)
                            {
                                if (_players.TryGetValue(seen.Key, out PlayerInfo player) &&
                                    !player.IsHost && now - seen.Value > PlayerTimeout)
                                    timedOut.Add(seen.Key);
                            }
                            foreach (string key in timedOut)
                            {
                                if (_players.TryGetValue(key, out PlayerInfo gone))
                                    Logger.Info("联机：成员心跳超时，已移出大厅（" +
                                        (string.IsNullOrEmpty(gone.Name) ? key : gone.Name) + "）");
                                _players.Remove(key);
                                _lastSeen.Remove(key);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "联机：清扫超时成员失败");
                    }
                }
            }

            private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
            {
                using (client)
                {
                    client.NoDelay = true;
                    NetworkStream stream = client.GetStream();
                    string remoteIp = GetRemoteIp(client);
                    try
                    {
                        while (!ct.IsCancellationRequested)
                        {
                            (string Type, byte[] Body)? frame = ReadRequest(stream);
                            if (frame is null)
                                break;
                            // 房间已解散：任何请求（心跳 / 端口查询 / 成员列表）都回 255 + 原因。
                            // 不主动断开，客人下一次心跳还能读到同一句，避免变成「连接错误」这种没头没尾的表现。
                            string closedNotice = _roomClosedNotice;
                            if (closedNotice is not null)
                            {
                                WriteResponse(stream, StatusError, Encoding.UTF8.GetBytes(closedNotice));
                                continue;
                            }
                            byte status = StatusOk;
                            byte[] body = Array.Empty<byte>();
                            switch (frame.Value.Type)
                            {
                                case TypePing:
                                    body = frame.Value.Body;
                                    break;
                                case TypeProtocols:
                                    body = Encoding.ASCII.GetBytes(string.Join('\0', SupportedProtocols));
                                    break;
                                case TypeServerPort:
                                {
                                    // 有固定大厅端口时永远报它：CE 只问一次，端口必须稳定。
                                    int reported = _announcePort > 0 ? _announcePort : _mcPort;
                                    if (reported <= 0)
                                    {
                                        status = StatusBadRequest;
                                    }
                                    else
                                    {
                                        body = new byte[2];
                                        body[0] = (byte)(reported >> 8);
                                        body[1] = (byte)reported;
                                    }
                                    break;
                                }
                                case TypePlayerPing:
                                    status = RegisterPlayer(frame.Value.Body, remoteIp);
                                    if (status == StatusError)
                                        body = Encoding.UTF8.GetBytes(KickedMarker + " 你已被房主移出该房间");
                                    break;
                                case TypePlayerList:
                                    body = Encoding.UTF8.GetBytes(SnapshotPlayers().ToString(Formatting.None));
                                    break;
                                case TypeGate:
                                    body = IssueGateTicket(Encoding.UTF8.GetString(frame.Value.Body), out status);
                                    break;
                                case TypeGameInfo:
                                    body = Encoding.UTF8.GetBytes(new JObject
                                    {
                                        ["port"] = _mcPort,
                                        ["running"] = _mcPort > 0,
                                        ["instance"] = _gameInstance,
                                        ["version"] = _gameVersion
                                    }.ToString(Formatting.None));
                                    break;
                                case TypePackage:
                                    LinkPackInfo pack = _pack;
                                    body = Encoding.UTF8.GetBytes(new JObject
                                    {
                                        ["available"] = pack is not null && pack.Available,
                                        ["name"] = pack?.Name ?? "",
                                        ["size"] = pack?.Size ?? 0,
                                        ["sha256"] = pack?.Sha256 ?? "",
                                        ["port"] = pack?.Port ?? 0,
                                        ["state"] = pack?.State ?? ""
                                    }.ToString(Formatting.None));
                                    break;
                                case TypeJoinReport:
                                    body = Array.Empty<byte>();
                                    status = StoreJoinReport(frame.Value.Body);
                                    break;
                                case TypeMemberState:
                                    body = Array.Empty<byte>();
                                    status = StoreMemberState(frame.Value.Body);
                                    break;
                                default:
                                    status = StatusBadRequest;
                                    break;
                            }
                            WriteResponse(stream, status, body);
                            if (status == StatusError)
                                break; // 被踢的这条连接不再服务
                        }
                    }
                    catch (IOException)
                    {
                        // 对端关闭，正常结束
                    }
                    catch (InvalidDataException ex)
                    {
                        Logger.Warn(ex, "联机：Scaffolding 收到畸形帧，已断开该连接");
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        Logger.Warn(ex, "联机：Scaffolding 处理连接出错");
                    }
                }
            }

            private byte RegisterPlayer(byte[] body, string remoteIp)
            {
                JObject profile;
                try
                {
                    profile = JObject.Parse(Encoding.UTF8.GetString(body));
                }
                catch (JsonException ex)
                {
                    Logger.Warn(ex, "联机：Scaffolding 心跳 JSON 解析失败");
                    return StatusBadRequest;
                }
                string machineId = profile["machine_id"]?.ToString() ?? "";
                if (string.IsNullOrEmpty(machineId))
                    return StatusBadRequest;
                lock (_playersLock)
                {
                    if (_kicked.Contains(machineId))
                        return StatusError;
                }
                string name = profile["name"]?.ToString() ?? "";
                bool isNew;
                lock (_playersLock)
                {
                    PlayerInfo old = _players.TryGetValue(machineId, out PlayerInfo found) ? found : null;
                    isNew = old is null;
                    _players[machineId] = new PlayerInfo
                    {
                        Name = string.IsNullOrEmpty(name) ? machineId : name,
                        MachineId = machineId,
                        Vendor = profile["vendor"]?.ToString() ?? "",
                        Kind = "GUEST",
                        RemoteIp = remoteIp,
                        // 延迟由 peer 表刷新，先沿用上一轮的值，避免每次心跳都掉成「拿不到」
                        PingMs = old is null ? -1 : old.PingMs
                    };
                    _lastSeen[machineId] = DateTime.UtcNow;
                }
                if (isNew)
                {
                    Logger.Info("联机：Scaffolding 有玩家加入（" + (string.IsNullOrEmpty(name) ? machineId : name) + "）");
                    try { PlayerJoined?.Invoke(name); } catch { /* 忽略回调异常 */ }
                }
                return StatusOk;
            }

            /// <summary>
            /// 为已登记成员发放网关凭据。未登记、已被踢、或房主没启用网关时一律回 32。
            /// </summary>
            private byte[] IssueGateTicket(string machineId, out byte status)
            {
                status = StatusOk;
                PCL.Core.Link.PclLinkGate.Host gate = Gate;
                machineId = (machineId ?? "").Trim();
                if (gate is null || string.IsNullOrEmpty(machineId))
                {
                    status = StatusBadRequest;
                    return Array.Empty<byte>();
                }
                lock (_playersLock)
                {
                    if (!_players.ContainsKey(machineId) || _kicked.Contains(machineId))
                    {
                        status = StatusBadRequest;
                        return Array.Empty<byte>();
                    }
                }
                (string ticket, DateTime expiresAt) = gate.IssueTicket(machineId);
                Logger.Info($"联机：已向 {machineId} 发放网关凭据（端口 {gate.Port}）");
                JObject body = new JObject
                {
                    ["port"] = gate.Port,
                    ["ticket"] = ticket,
                    ["expiresAt"] = expiresAt.ToString("o")
                };
                return Encoding.UTF8.GetBytes(body.ToString(Formatting.None));
            }

            private JArray SnapshotPlayers()
            {
                JArray array = new JArray();
                lock (_playersLock)
                {
                    foreach (PlayerInfo player in _players.Values)
                    {
                        JObject json = player.ToJson();
                        if (player.IsHost)
                        {
                            // 房主自己也带一份状态，成员点开房主卡片时不必再单独查 c:game_info
                            MemberState.Write(json, new MemberState
                            {
                                MachineId = player.MachineId,
                                Name = player.Name,
                                GameRunning = _mcPort > 0,
                                GameInstance = _gameInstance,
                                GameVersion = _gameVersion,
                                GamePort = _mcPort,
                                Time = DateTime.Now
                            });
                        }
                        else if (_memberStates.TryGetValue(player.MachineId, out MemberState state))
                        {
                            MemberState.Write(json, state);
                        }
                        array.Add(json);
                    }
                }
                return array;
            }

            private static string GetRemoteIp(TcpClient client)
            {
                try
                {
                    return client.Client.RemoteEndPoint is IPEndPoint point ? point.Address.ToString() : "";
                }
                catch
                {
                    return "";
                }
            }

            public void Dispose()
            {
                if (_disposed)
                    return;
                _disposed = true;
                try { _cts.Cancel(); } catch { /* 忽略 */ }
                try { _listener.Stop(); } catch { /* 忽略 */ }
                try { _mcForward?.Stop(); } catch { /* 忽略 */ }
                _cts.Dispose();
            }
        }

        #endregion

        #region 加入侧客户端

        /// <summary>
        /// 加入侧的 Scaffolding 客户端：握手、请求房主 MC 端口、维持心跳。
        /// </summary>
        public sealed class Client : IDisposable
        {
            private readonly TcpClient _tcp = new TcpClient();
            private readonly object _sync = new object();
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private NetworkStream _stream;
            private Task _heartbeatTask;
            private JObject _profile;
            private bool _disposed;

            /// <summary>最近一次拿到的玩家列表（可为空）。</summary>
            public JArray LastPlayers { get; private set; }

            /// <summary>最近一次 <c>c:ping</c> 往返（毫秒），-1 表示还没测到。</summary>
            public int HostPingMs { get; private set; } = -1;

            /// <summary>
            /// 每次心跳时取一份本机联机状态上报给房主（<c>c:member_state</c>）；
            /// 为 null 或返回 null 表示不上报（房主是旧版 / CE 时会静默失败）。
            /// </summary>
            public Func<MemberState> StateProvider { get; set; }

            /// <summary>被房主移出房间时触发（参数是房主给的说明）。</summary>
            public event Action<string> Kicked;

            /// <summary>连接并完成首次握手（对方要求先发一次 <c>c:player_ping</c>）。</summary>
            public void Connect(string host, int port, string playerName)
            {
                MachineIdDisplayName = playerName ?? "";
                _profile = BuildProfile(playerName, GetMachineId(), DefaultVendor, null);
                _tcp.NoDelay = true;
                _tcp.Connect(host, port);
                _stream = _tcp.GetStream();
                SendRequest(TypePlayerPing, Encoding.UTF8.GetBytes(_profile.ToString(Formatting.None)));
                _heartbeatTask = Task.Run(() => HeartbeatLoopAsync(_cts.Token));
                Logger.Info($"联机：Scaffolding 已连上房主服务 {host}:{port}");
            }

            private async Task HeartbeatLoopAsync(CancellationToken ct)
            {
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(5000, ct).ConfigureAwait(false);
                        SendRequest(TypePlayerPing, Encoding.UTF8.GetBytes(_profile.ToString(Formatting.None)));
                        ReportMemberState();
                        // 心跳里顺便量一次到房主的往返，作为房间卡片上的「延迟」
                        long begin = Environment.TickCount64;
                        SendRequest(TypePing, Array.Empty<byte>());
                        HostPingMs = (int)Math.Min(int.MaxValue, Environment.TickCount64 - begin);
                        byte[] body = SendRequest(TypePlayerList, Array.Empty<byte>());
                        try
                        {
                            LastPlayers = JArray.Parse(Encoding.UTF8.GetString(body));
                        }
                        catch (JsonException)
                        {
                            // 列表拿不到不影响联机
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (LinkKickedException ex)
                    {
                        Logger.Warn("联机：已被房主移出房间（" + ex.Message + "）");
                        try { Kicked?.Invoke(ex.Message); } catch { /* 忽略回调异常 */ }
                        HostPingMs = -1;
                        break;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "联机：Scaffolding 心跳失败，房主可能已关闭");
                        HostPingMs = -1;
                        break;
                    }
                }
            }

            /// <summary>向房主索取真实的 Minecraft 服务器端口。</summary>
            public ushort GetServerPort()
            {
                byte[] body = SendRequest(TypeServerPort, Array.Empty<byte>());
                if (body.Length != 2)
                    throw new InvalidDataException("房主返回的端口长度不正确");
                return (ushort)((body[0] << 8) | body[1]);
            }

            /// <summary>
            /// 宽松版本：房主还没开局域网时 <c>c:server_port</c> 回状态 32，这里当成「端口 0」而不是错误。
            /// <para>
            /// 只有 pcl-next 大厅允许「先建房、后开服」，加入者要能先进大厅等端口；
            /// 被踢（255）仍然照常向上抛，不能把「房间已解散」也吞成 0。
            /// </para>
            /// </summary>
            /// <returns>拿到有效端口返回 true；房主暂未开服返回 false，<paramref name="port"/> 为 0。</returns>
            public bool TryGetServerPort(out ushort port)
            {
                try
                {
                    port = GetServerPort();
                    return port > 0;
                }
                catch (LinkKickedException)
                {
                    throw;
                }
                catch (IOException ex)
                {
                    Logger.Info("联机：房主暂未提供 MC 端口（" + ex.Message + "），先当 0 处理");
                    port = 0;
                    return false;
                }
            }

            /// <summary>
            /// 查询房主当前游戏槽位；房主不是 pcl-next 时不认识该类型，返回 32 → 这里返回 null。
            /// </summary>
            public GameSlotInfo GetGameInfo()
            {
                try
                {
                    byte[] body = SendRequest(TypeGameInfo, Array.Empty<byte>());
                    if (body.Length == 0)
                        return null;
                    JObject json = JObject.Parse(Encoding.UTF8.GetString(body));
                    return new GameSlotInfo
                    {
                        Port = (int?)json["port"] ?? 0,
                        Running = (bool?)json["running"] ?? false,
                        Instance = (string)json["instance"] ?? "",
                        Version = (string)json["version"] ?? ""
                    };
                }
                catch (IOException)
                {
                    // 32 拒绝在协议层会抛 IOException；当作「对方没有这个扩展」处理
                    return null;
                }
            }

            /// <summary>
            /// 查询房主的联机包元信息；房主不是 pcl-next 或还没放包时返回 null。
            /// </summary>
            public LinkPackInfo GetPackInfo()
            {
                try
                {
                    byte[] body = SendRequest(TypePackage, Array.Empty<byte>());
                    if (body.Length == 0)
                        return null;
                    JObject json = JObject.Parse(Encoding.UTF8.GetString(body));
                    return new LinkPackInfo
                    {
                        Available = (bool?)json["available"] ?? false,
                        Name = (string)json["name"] ?? "",
                        Size = (long?)json["size"] ?? 0,
                        Sha256 = (string)json["sha256"] ?? "",
                        Port = (int?)json["port"] ?? 0,
                        State = (string)json["state"] ?? ""
                    };
                }
                catch (IOException)
                {
                    return null;
                }
            }

            /// <summary>
            /// 把本机的进服结果回报给房主（房主不是 pcl-next 时静默忽略）。
            /// 失败时带上后台分析器的类别、结论、建议与日志摘录。
            /// </summary>
            public void ReportJoin(string state, string reason, string category, string suggestion, string evidence)
            {
                try
                {
                    JObject json = new JObject
                    {
                        ["machine_id"] = GetMachineId(),
                        ["name"] = MachineIdDisplayName,
                        ["state"] = state ?? "",
                        ["reason"] = reason ?? "",
                        ["category"] = category ?? "",
                        ["suggestion"] = suggestion ?? "",
                        ["evidence"] = evidence ?? ""
                    };
                    SendRequest(TypeJoinReport, Encoding.UTF8.GetBytes(json.ToString(Formatting.None)));
                }
                catch (LinkKickedException)
                {
                    // 已被踢，心跳那边会统一报，这里不重复
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "联机：回报进服结果失败");
                }
            }

            /// <summary>本机在玩家列表里显示的名字（回报进服结果时带给房主）。</summary>
            internal string MachineIdDisplayName { get; set; } = "";

            /// <summary>
            /// 上报一次本机联机状态。房主不认识该类型（旧版 / CE）时协议层会回 32，
            /// 这里当作「对方没有这个扩展」静默吞掉，不影响心跳。
            /// </summary>
            private void ReportMemberState()
            {
                Func<MemberState> provider = StateProvider;
                if (provider is null)
                    return;
                MemberState state;
                try
                {
                    state = provider();
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "联机：取本机状态失败");
                    return;
                }
                if (state is null || state.Time == DateTime.MinValue)
                    return;
                // 延迟只可能由加入者自己量（房主看不见经 EasyTier 转发后的真实来源 IP），随状态一起带上
                if (HostPingMs >= 0)
                    state.HostPing = HostPingMs;
                try
                {
                    SendRequest(TypeMemberState, Encoding.UTF8.GetBytes(state.ToJson().ToString(Formatting.None)));
                }
                catch (LinkKickedException)
                {
                    throw;
                }
                catch (IOException)
                {
                    // 对方不认这个扩展，忽略
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "联机：上报本机状态失败");
                }
            }

            /// <summary>向房主索取准入网关凭据；房主未启用网关时返回 null。</summary>
            public PCL.Core.Link.PclLinkScaffoldClient.GateInfo GetGate()
            {
                try
                {
                    byte[] body = SendRequest(TypeGate, Encoding.UTF8.GetBytes(GetMachineId()));
                    if (body.Length == 0)
                        return null;
                    JObject json = JObject.Parse(Encoding.UTF8.GetString(body));
                    string ticket = (string)json["ticket"] ?? "";
                    if (string.IsNullOrEmpty(ticket))
                        return null;
                    return new PCL.Core.Link.PclLinkScaffoldClient.GateInfo
                    {
                        Port = (int?)json["port"] ?? 0,
                        Ticket = ticket,
                        ExpiresAt = DateTime.TryParse((string)json["expiresAt"] ?? "", out DateTime exp)
                            ? exp
                            : DateTime.UtcNow.AddHours(12)
                    };
                }
                catch (IOException)
                {
                    // 老房主不认 c:gate，按 32 拒绝；当作「没有网关」回退直连
                    return null;
                }
            }

            private byte[] SendRequest(string type, byte[] body)
            {
                lock (_sync)
                {
                    if (_stream is null)
                        throw new IOException("Scaffolding 连接尚未建立");
                    WriteRequest(_stream, type, body);
                    (byte status, byte[] responseBody) = ReadResponse(_stream);
                    if (status == StatusError)
                    {
                        string text = responseBody.Length > 0 ? Encoding.UTF8.GetString(responseBody) : "";
                        // 房主侧为了兼容 CE 会在正文前加 KICKED 标记，展示给用户时剥掉
                        if (text.StartsWith(KickedMarker, StringComparison.Ordinal))
                            text = text.Substring(KickedMarker.Length).Trim();
                        throw new LinkKickedException(string.IsNullOrWhiteSpace(text) ? "你已被房主移出该房间" : text);
                    }
                    if (status != StatusOk)
                    {
                        throw new IOException("房主拒绝了请求（" + type + "），状态码 " + status);
                    }
                    return responseBody;
                }
            }

            public void Dispose()
            {
                if (_disposed)
                    return;
                _disposed = true;
                try { _cts.Cancel(); } catch { /* 忽略 */ }
                try { _stream?.Dispose(); } catch { /* 忽略 */ }
                try { _tcp.Close(); } catch { /* 忽略 */ }
                _cts.Dispose();
            }
        }

        #endregion

    }

    /// <summary>被房主移出房间（Scaffolding 服务对心跳回 255）。</summary>
    public sealed class LinkKickedException : Exception
    {
        public LinkKickedException(string message) : base(message) { }
    }

    /// <summary>房主当前游戏槽位快照（<c>c:game_info</c> 的响应）。</summary>
    public sealed class GameSlotInfo
    {
        /// <summary>房主本机 MC 端口；0 表示房主没有开服。</summary>
        public int Port { get; init; }
        /// <summary>房主当前是否处于「已开服」状态。</summary>
        public bool Running { get; init; }
        /// <summary>当前实例名。</summary>
        public string Instance { get; init; } = "";
        /// <summary>当前版本文案（人读）。</summary>
        public string Version { get; init; } = "";
    }

    /// <summary>联机导入包元信息（<c>c:package</c> 的响应，只有元信息，没有文件本体）。</summary>
    public sealed class LinkPackInfo
    {
        /// <summary>房主是否已经把包放出来（可下载）。</summary>
        public bool Available { get; init; }
        /// <summary>包文件名。</summary>
        public string Name { get; init; } = "";
        /// <summary>包字节数。</summary>
        public long Size { get; init; }
        /// <summary>包 SHA256（小写十六进制），下载后用于校验。</summary>
        public string Sha256 { get; init; } = "";
        /// <summary>房主只读直传端口。</summary>
        public int Port { get; init; }
        /// <summary>房主侧的联机包状态文案（如「正在生成…」「生成失败：…」），用于给成员解释为什么还下不了。</summary>
        public string State { get; init; } = "";
    }
}
