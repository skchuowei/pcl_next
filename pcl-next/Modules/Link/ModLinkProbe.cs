using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MeloongCore;

namespace PCL
{

    /// <summary>
    /// 局域网端口探测（pcl-next 自研）。
    /// <para>
    /// 房主在游戏里点「对局域网开放」后，MC 会把端口随机绑到一个高位端口，玩家既不知道也没法抄。
    /// 这里用三条路径自动拿到它：
    /// ① 游戏日志增量（<c>Started serving on 5xxxx</c> 一类行）；
    /// ② 直接枚举游戏进程名下处于 LISTEN 的 TCP 端口（日志行随版本 / 加载器变化时的兜底）；
    /// ③ 都失败时由界面让玩家手动填。
    /// </para>
    /// <para>探测只在「实际启动的那个实例」上做，跟版本选择页选中的是哪一个无关。</para>
    /// </summary>
    public static class ModLinkProbe
    {

        #region 常量

        /// <summary>端口来源文案：日志。</summary>
        public const string SourceLog = "日志";
        /// <summary>端口来源文案：进程端口。</summary>
        public const string SourceProcess = "进程端口";
        /// <summary>端口来源文案：手动填写。</summary>
        public const string SourceManual = "手动";

        /// <summary>轮询间隔（毫秒）。游戏开局域网通常发生在启动后几十秒内，1 秒足够。</summary>
        private const int PollIntervalMs = 1000;

        /// <summary>每轮询若干次才去枚举一次进程端口，避免频繁调系统 API。</summary>
        private const int ProcessProbeEvery = 5;

        /// <summary>
        /// 认得的「开局域网」日志行。不同版本 / 加载器的措辞不一样，这里一并收：
        /// 1.19+ 与多数加载器是 Started serving on，部分版本是 Local game hosted on port。
        /// </summary>
        private static readonly Regex[] LogPatterns =
        {
            new Regex(@"Started serving on (\d{2,5})", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"Local game hosted on port (\d{2,5})", RegexOptions.Compiled | RegexOptions.IgnoreCase),
            new Regex(@"Opening LAN on port (\d{2,5})", RegexOptions.Compiled | RegexOptions.IgnoreCase)
        };

        #endregion

        #region 状态

        private static CancellationTokenSource _cts;
        private static int _pid;
        private static string _instanceDir = "";
        private static int _sourceOffset = -1;
        private static string _partialLine = "";
        private static int _lastPort;
        private static readonly object _lock = new object();

        /// <summary>当前是否正在探测。</summary>
        public static bool IsWatching
        {
            get
            {
                lock (_lock)
                    return _cts is not null;
            }
        }

        #endregion

        #region 对外入口

        /// <summary>
        /// 开始盯一个已经启动的游戏进程。
        /// </summary>
        /// <param name="instanceDir">实际启动实例的内容目录（<c>PathIndie</c>），用来找 logs\latest.log。</param>
        /// <param name="pid">游戏进程 PID。</param>
        /// <param name="excludePorts">要排除的本机保留端口（联机模块 / 网关 / 本地转发等）。</param>
        /// <param name="onPort">拿到端口时回调（端口, 来源文案），可能被调用多次（换世界后端口会变）。</param>
        public static void Watch(string instanceDir, int pid, IEnumerable<int> excludePorts, Action<int, string> onPort)
        {
            Stop();
            if (pid <= 0 || string.IsNullOrWhiteSpace(instanceDir))
                return;
            CancellationTokenSource cts = new CancellationTokenSource();
            HashSet<int> exclude = new HashSet<int>();
            if (excludePorts is not null)
            {
                foreach (int port in excludePorts)
                {
                    if (port > 0)
                        exclude.Add(port);
                }
            }
            lock (_lock)
            {
                _cts = cts;
                _pid = pid;
                _instanceDir = instanceDir;
                _sourceOffset = -1;
                _partialLine = "";
                _lastPort = 0;
            }
            Logger.Info($"联机：开始探测局域网端口（PID {pid}，{instanceDir}）");
            _ = Task.Run(() => LoopAsync(cts.Token, exclude, onPort));
        }

        /// <summary>停止探测（换实例、退出游戏、关房间时调用）。</summary>
        public static void Stop()
        {
            CancellationTokenSource cts;
            lock (_lock)
            {
                cts = _cts;
                _cts = null;
                _pid = 0;
                _instanceDir = "";
                _sourceOffset = -1;
                _partialLine = "";
            }
            if (cts is null)
                return;
            try { cts.Cancel(); } catch { /* 忽略 */ }
            try { cts.Dispose(); } catch { /* 忽略 */ }
        }

        /// <summary>解析一行日志里的端口；解析不到返回 0。</summary>
        public static int ParseLogPort(string line)
        {
            if (string.IsNullOrEmpty(line))
                return 0;
            foreach (Regex pattern in LogPatterns)
            {
                Match match = pattern.Match(line);
                if (!match.Success)
                    continue;
                if (!int.TryParse(match.Groups[1].Value, out int port))
                    continue;
                if (port >= 1024 && port <= 65535)
                    return port;
            }
            return 0;
        }

        #endregion

        #region 探测循环

        private static async Task LoopAsync(CancellationToken ct, HashSet<int> exclude, Action<int, string> onPort)
        {
            int tick = 0;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(PollIntervalMs, ct).ConfigureAwait(false);
                    if (!IsProcessAlive())
                        return;
                    int port = ReadPortFromLog();
                    string source = SourceLog;
                    if (port <= 0 && tick % ProcessProbeEvery == 0)
                    {
                        port = ReadPortFromProcess(exclude);
                        source = SourceProcess;
                    }
                    tick++;
                    if (port > 0 && port != _lastPort)
                    {
                        _lastPort = port;
                        Logger.Info($"联机：探测到局域网端口 {port}（{source}）");
                        try { onPort?.Invoke(port, source); } catch (Exception ex) { Logger.Warn(ex, "联机：端口回调失败"); }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "联机：端口探测循环出错");
                }
            }
        }

        private static bool IsProcessAlive()
        {
            int pid;
            lock (_lock)
                pid = _pid;
            if (pid <= 0)
                return false;
            try
            {
                using Process process = Process.GetProcessById(pid);
                return !process.HasExited;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 增量读日志：每次只看新追加的字节，避免把上一局的开服行当成本局的端口。
        /// 文件被轮转（长度变小）时从头再来。
        /// </summary>
        private static int ReadPortFromLog()
        {
            string dir;
            lock (_lock)
                dir = _instanceDir;
            if (string.IsNullOrEmpty(dir))
                return 0;
            string logPath = Path.Combine(dir, "logs", "latest.log");
            if (!File.Exists(logPath))
                return 0;
            try
            {
                long length = new FileInfo(logPath).Length;
                if (_sourceOffset < 0 || length < _sourceOffset)
                {
                    // 第一次从当前位置开始跟：启动前的老行不算本局端口
                    _sourceOffset = (int)Math.Min(int.MaxValue, length);
                    _partialLine = "";
                    return 0;
                }
                if (length == _sourceOffset)
                    return 0;
                using FileStream stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                stream.Seek(_sourceOffset, SeekOrigin.Begin);
                byte[] buffer = new byte[64 * 1024];
                StringBuilder text = new StringBuilder();
                int read;
                while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    text.Append(Encoding.UTF8.GetString(buffer, 0, read));
                    _sourceOffset += read;
                    if (_sourceOffset > 512 * 1024 * 1024)
                        _sourceOffset = 0; // 极端情况下只保留最近，防止 int 溢出
                }
                string chunk = _partialLine + text;
                string[] lines = chunk.Split('\n');
                _partialLine = lines.Length > 0 ? lines[^1] : "";
                int port = 0;
                for (int i = 0; i < lines.Length - 1; i++)
                {
                    int parsed = ParseLogPort(lines[i]);
                    if (parsed > 0)
                        port = parsed; // 取最新一条：换世界会重新开服
                }
                return port;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：读取游戏日志失败");
                return 0;
            }
        }

        /// <summary>
        /// 枚举某个进程名下处于 LISTEN 的 TCP 端口，排除保留端口，取最大的一个
        /// （MC 开局域网用的是随机高位端口，比网关 / 协议端口大得多）。
        /// </summary>
        private static int ReadPortFromProcess(HashSet<int> exclude)
        {
            int pid;
            lock (_lock)
                pid = _pid;
            if (pid <= 0)
                return 0;
            int[] ports = ListenPortsOf(pid);
            int best = 0;
            foreach (int port in ports)
            {
                if (port < 1024 || exclude.Contains(port))
                    continue;
                if (port > best)
                    best = port;
            }
            return best;
        }

        #endregion

        #region 进程端口枚举（iphlpapi）

        private const int AfInet = 2;
        /// <summary>
        /// <c>TCP_TABLE_OWNER_PID_LISTENER</c>。注意这个枚举在 iphlpapi.h 里是从 0 开始排的：
        /// 0=BASIC_LISTENER、1=BASIC_CONNECTIONS、2=BASIC_ALL、3=OWNER_PID_LISTENER、
        /// 4=OWNER_PID_CONNECTIONS、5=OWNER_PID_ALL……传 4 会拿到「已建立连接」而不是监听端口。
        /// </summary>
        private const int TcpTableOwnerPidListener = 3;
        private const int ErrorInsufficientBuffer = 122;

        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern int GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass,
            int reserved);

        /// <summary>
        /// 取指定进程正在监听的 TCP 端口。读不到（权限 / 平台不支持）时返回空数组，不算错误。
        /// </summary>
        public static int[] ListenPortsOf(int pid)
        {
            if (pid <= 0)
                return Array.Empty<int>();
            try
            {
                int size = 0;
                int result = GetExtendedTcpTable(IntPtr.Zero, ref size, true, AfInet, TcpTableOwnerPidListener, 0);
                if (result != ErrorInsufficientBuffer && result != 0)
                    return Array.Empty<int>();
                if (size <= 0)
                    return Array.Empty<int>();
                IntPtr table = Marshal.AllocHGlobal(size);
                try
                {
                    result = GetExtendedTcpTable(table, ref size, true, AfInet, TcpTableOwnerPidListener, 0);
                    if (result != 0)
                        return Array.Empty<int>();
                    int count = Marshal.ReadInt32(table);
                    if (count <= 0)
                        return Array.Empty<int>();
                    List<int> ports = new List<int>();
                    long rowPtr = (long)table + 4;
                    // MIB_TCPROW_OWNER_PID 24 字节：state / localAddr / localPort / remoteAddr / remotePort / pid
                    for (int i = 0; i < count; i++)
                    {
                        long current = rowPtr + i * 24L;
                        int owner = Marshal.ReadInt32((IntPtr)current, 20);
                        if (owner != pid)
                            continue;
                        int rawPort = Marshal.ReadInt32((IntPtr)current, 8);
                        int port = (((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF)) & 0xFFFF;
                        if (port > 0)
                            ports.Add(port);
                    }
                    return ports.ToArray();
                }
                finally
                {
                    Marshal.FreeHGlobal(table);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：枚举进程端口失败");
                return Array.Empty<int>();
            }
        }

        #endregion

        #region 已建立连接（判断成员是否真的进了服）

        /// <summary><c>TCP_TABLE_OWNER_PID_CONNECTIONS</c>（0 起排第 4 个）。</summary>
        private const int TcpTableOwnerPidConnections = 4;
        /// <summary>MIB_TCP_STATE ESTABLISHED。</summary>
        private const int TcpStateEstablished = 5;

        /// <summary>
        /// 判断指定进程是否已经和 <paramref name="remoteIp"/>:<paramref name="remotePort"/> 建立了 TCP 连接。
        /// <para>
        /// 这是「成员是不是真的进服了」最可靠的判据：不看日志措辞、不依赖版本，
        /// 只看那条 loopback 连接在不在。读不到时返回 false（不算错误）。
        /// </para>
        /// </summary>
        public static bool HasEstablishedTo(int pid, string remoteIp, int remotePort)
        {
            if (pid <= 0 || remotePort <= 0)
                return false;
            uint expectedAddr = IpToNetworkOrder(remoteIp);
            try
            {
                int size = 0;
                int result = GetExtendedTcpTable(IntPtr.Zero, ref size, true, AfInet, TcpTableOwnerPidConnections, 0);
                if (result != ErrorInsufficientBuffer && result != 0)
                    return false;
                if (size <= 0)
                    return false;
                IntPtr table = Marshal.AllocHGlobal(size);
                try
                {
                    result = GetExtendedTcpTable(table, ref size, true, AfInet, TcpTableOwnerPidConnections, 0);
                    if (result != 0)
                        return false;
                    int count = Marshal.ReadInt32(table);
                    if (count <= 0)
                        return false;
                    long rowPtr = (long)table + 4;
                    // MIB_TCPROW_OWNER_PID 24 字节：state(0) / localAddr(4) / localPort(8) /
                    // remoteAddr(12) / remotePort(16) / pid(20)，端口与地址都是网络序
                    for (int i = 0; i < count; i++)
                    {
                        long current = rowPtr + i * 24L;
                        if (Marshal.ReadInt32((IntPtr)current, 20) != pid)
                            continue;
                        if (Marshal.ReadInt32((IntPtr)current, 0) != TcpStateEstablished)
                            continue;
                        int rawPort = Marshal.ReadInt32((IntPtr)current, 16);
                        int port = (((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF)) & 0xFFFF;
                        if (port != remotePort)
                            continue;
                        if (expectedAddr != 0 && (uint)Marshal.ReadInt32((IntPtr)current, 12) != expectedAddr)
                            continue;
                        return true;
                    }
                    return false;
                }
                finally
                {
                    Marshal.FreeHGlobal(table);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：枚举进程连接失败");
                return false;
            }
        }

        /// <summary>把 "127.0.0.1" 这类点分地址转成表里存的网络序原始值；空或非法返回 0（表示不校验地址）。</summary>
        private static uint IpToNetworkOrder(string ip)
        {
            if (string.IsNullOrWhiteSpace(ip))
                return 0;
            string[] parts = ip.Split('.');
            if (parts.Length != 4)
                return 0;
            uint value = 0;
            foreach (string part in parts)
            {
                if (!byte.TryParse(part, out byte b))
                    return 0;
                value = (value << 8) | b;
            }
            // 表里存的是网络序整数，x86 上按小端读出来等于字节反转
            return ((value & 0x000000FFu) << 24) | ((value & 0x0000FF00u) << 8) |
                   ((value & 0x00FF0000u) >> 8) | ((value & 0xFF000000u) >> 24);
        }

        #endregion

    }
}
