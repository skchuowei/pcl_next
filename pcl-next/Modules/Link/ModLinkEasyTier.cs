using System;
using MeloongCore;
using MeloongCore.Extensions;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using PCL.Download;

namespace PCL
{

    /// <summary>
    /// EasyTier 运行环境的自管理：下载 → 校验 → 解压 → 启动/停止 → 状态查询。
    /// <para>
    /// 本类为 pcl-next 自研实现，不依赖上游 <c>ModSecret.ServerConfig</c>、也不走旧的
    /// 「联机模块」加载器链路（旧链路在开源构建里拿不到配置、下载进度也容易卡死）。
    /// 网络层只用 EasyTier 社区公共节点（列表见 <see cref="PublicPeers"/>），无自建服务。
    /// </para>
    /// </summary>
    public static class ModLinkEasyTier
    {

        #region 常量与路径

        /// <summary>内置 EasyTier 版本（与发行包文件名一致）。</summary>
        public const string Version = "2.6.4";

        private const string ReleaseBase = "https://github.com/EasyTier/EasyTier/releases/download/v" + Version;
        private const string ReleaseName = "easytier-windows-{arch}-v" + Version + ".zip";

        /// <summary>发行包体积上限：实测约 32 MB，留 200 MB 余量，防止被镜像塞入异常大文件。</summary>
        private const long LinkMaxBytes = 200L * 1024 * 1024;
        /// <summary>发行包体积下限：低于 5 MB 视为下载损坏（正常包 30 MB 以上）。</summary>
        private const long LinkMinBytes = 5L * 1024 * 1024;

        /// <summary>
        /// 联机模块的下载源前缀（空串 = GitHub 直连，排最后）。
        /// <para>
        /// 2026-11-22 实测（本机、32 MB 的 <c>easytier-windows-x86_64-v2.6.4.zip</c>）：
        /// GitHub 直连只有 24 KB/s（整包要 20 分钟以上），gh-proxy 单连接 210 KB/s、6 连接 530 KB/s；
        /// ghfast 当日超时、ghproxy.net 返回 500。顺序只是起点，真正的取舍由下载前的测速决定，
        /// 慢源/死源不会被选中。
        /// </para>
        /// </summary>
        private static readonly string[] DownloadPrefixes =
        {
            "https://gh-proxy.com/",
            "https://cdn.gh-proxy.com/",
            "https://ghfast.top/",
            "https://ghproxy.net/",
            ""
        };

        /// <summary>测速取样量：每个候选只拉 256 KB 首段，够判断量级又不至于白耗流量。</summary>
        private const int ProbeBytes = 256 * 1024;
        /// <summary>单候选测速超时；死源 8 s 内必须被淘汰，不能让它拖住整次下载。</summary>
        private const int ProbeTimeoutMs = 8000;
        /// <summary>测速判定可用的最低吞吐；低于此值的源留在列表里也只会拖慢整包。</summary>
        private const double ProbeMinKbPerSecond = 20;

        /// <summary>
        /// 公共节点（社区免费共享，无 SLA，仅作发现与中转）。
        /// <para>
        /// 2026-11-20 实测：原先内置的 <c>public.easytier.top</c> / <c>public2.easytier.cn</c> 已无 A 记录
        /// （权威 DNS 返回 NXDOMAIN），房主接不上任何中转集群，外网加入者拿到邀请码也发现不了房间。
        /// 这里换成社区节点监控页（info.qtet.cn/uptime/easytier）在册、且 Windows 与云端 Linux 双向 TCP 可达的节点。
        /// </para>
        /// </summary>
        public static readonly string[] PublicPeers =
        {
            "tcp://225284.xyz:11010",
            "tcp://easytier.weiai.org.cn:11010",
            "tcp://183.230.36.171:11010",
            "tcp://et.sumnight.top:11010"
        };

        /// <summary>
        /// PCL2-CE（Scaffolding）默认使用的节点池。
        /// <para>
        /// EasyTier 的节点发现只在「同一个中转节点」内部发生：两边各自连不同的节点，就永远
        /// 在对方 peer 列表里看不到彼此，邀请码 / 密钥 / 加密参数全对齐也没用。
        /// 2026-11-22 实测（CE 端日志 + 双方 core 的 <c>peer -o json</c>）：CE 客户端实际只连上
        /// <c>PublicServer_Zkitefly-Easytier</c>，房主侧连上的是 Murphy / WIN-JN6 / hzh-sh-101 /
        /// kk-l1tx 四个社区节点，两边中继不在同一座岛。以下整组照抄 CE 启动参数里的默认值
        /// （含 UDP / QUIC / faketcp / https 各条目），让房主也站到 CE 那座岛上；不可达的条目
        /// core 会忽略，不影响社区节点。
        /// </para>
        /// </summary>
        public static readonly string[] CePublicPeers =
        {
            "udp://pysio-alpha.et.pclc.cc:23313",
            "quic://pysio-alpha.et.pclc.cc:23314",
            "faketcp://pysio-alpha.et.pclc.cc:23315",
            "tcp://public.easytier.top:11010",
            "tcp://public2.easytier.cn:54321",
            "https://etnode.zkitefly.eu.org/node1",
            "https://etnode.zkitefly.eu.org/node2",
            "https://etnode.zkitefly.eu.org/-node1",
            "https://etnode.zkitefly.eu.org/-node2"
        };

        /// <summary>
        /// 过滤掉当前平台注定连不上的节点条目（2026-12-19 新增）。
        /// <para>
        /// <c>faketcp://</c> 要把原始套接字绑到指定网卡：Windows 上 EasyTier 按网卡名解析，
        /// 本机实测每约 0.5 秒报一次 <c>Network interface 'WLAN' not found</c> 并无限重试，
        /// 一次联机 8 分钟刷出 612 行日志、连接永远建不起来。
        /// 同一个节点另有 <c>udp://</c> 与 <c>quic://</c> 两条通道，去掉 faketcp 不影响连通性；
        /// 用户手填的自定义节点也走这里，避免同样的刷屏。
        /// </para>
        /// </summary>
        public static IEnumerable<string> FilterSupportedPeers(IEnumerable<string> peers)
        {
            if (peers is null)
                yield break;
            foreach (string peer in peers)
            {
                if (string.IsNullOrWhiteSpace(peer))
                    continue;
                string trimmed = peer.Trim();
                if (OperatingSystem.IsWindows() &&
                    trimmed.StartsWith("faketcp://", StringComparison.OrdinalIgnoreCase))
                {
                    Logger.Info($"[联机] 跳过不受支持的节点协议（Windows 无法绑定原始套接字）：{trimmed}");
                    continue;
                }
                yield return trimmed;
            }
        }

        private static string RootDir => Paths.AppDataThenName + @"Link\EasyTier\";
        private static string CorePath => RootDir + "easytier-core.exe";
        private static string CliPath => RootDir + "easytier-cli.exe";

        /// <summary>当前架构的发行包完整地址。自检与诊断直接取这里，避免第二份 URL 常量。</summary>
        internal static string PackageUrl => $"{ReleaseBase}/{ReleaseName.Replace("{arch}", GetArchName())}";

        /// <summary>联机模块是否已经可用（两个可执行文件都存在）。</summary>
        public static bool IsReady => File.Exists(CorePath) && File.Exists(CliPath);

        #endregion

        #region 安装

        private static string GetArchName()
        {
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "x86_64",
                Architecture.X86 => "i686",
                Architecture.Arm64 => "arm64",
                _ => "x86_64"
            };
        }

        /// <summary>
        /// 确保 EasyTier 已安装。已安装则立即返回；否则下载并解压到 <see cref="RootDir"/>。
        /// 下载先给 <see cref="DownloadPrefixes"/> 里的镜像/直连测速，再交给
        /// <see cref="DownloadEngine"/> 做多源多分块下载；慢源与死源由测速和引擎的慢源轮换共同淘汰。
        /// </summary>
        /// <param name="onStatus">进度回调（文案，已包含百分比），会在后台线程调用。</param>
        public static async Task EnsureAsync(Action<string> onStatus, CancellationToken ct)
        {
            if (IsReady)
                return;
            Directory.CreateDirectory(RootDir);
            string arch = GetArchName();
            string zipName = ReleaseName.Replace("{arch}", arch);
            string zipUrl = $"{ReleaseBase}/{zipName}";
            string zipPath = Path.Combine(Path.GetTempPath(), "pclnext-easytier-" + Guid.NewGuid().ToString("N") + ".zip");

            try
            {
                // 下载单独包一层：只有这一段失败才该说「下载源不可用」，
                // 解压 / 复制失败要保留原始异常，别误报成网络问题
                try
                {
                    await DownloadPackageAsync(zipUrl, zipPath, onStatus, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new Exception("联机模块下载失败（所有下载源都不可用）：" + ex.Message, ex);
                }

                onStatus("正在解压联机模块…");
                string extractDir = Path.Combine(Path.GetTempPath(), "pclnext-easytier-" + Guid.NewGuid().ToString("N"));
                try
                {
                    ZipFile.ExtractToDirectory(zipPath, extractDir, true);
                    string[] cores = Directory.GetFiles(extractDir, "easytier-core.exe", SearchOption.AllDirectories);
                    if (cores.Length == 0)
                        throw new Exception("联机模块压缩包里没有 easytier-core.exe，下载可能损坏");
                    string sourceDir = Path.GetDirectoryName(cores[0]);
                    foreach (string file in Directory.GetFiles(sourceDir))
                        File.Copy(file, Path.Combine(RootDir, Path.GetFileName(file)), true);
                }
                finally
                {
                    try { if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true); } catch { /* 忽略清理失败 */ }
                }

                if (!IsReady)
                    throw new Exception("联机模块安装后仍不完整，请检查目录写入权限：" + RootDir);
                onStatus("联机模块已就绪");
            }
            finally
            {
                SafeDelete(zipPath);
            }
        }

        private static void SafeDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { /* 忽略 */ }
        }

        /// <summary>自检用：只跑「测速 + 多源多分块下载」到指定临时文件，不解压、不安装。</summary>
        internal static Task DownloadPackageForTestAsync(string targetPath, Action<string> onStatus, CancellationToken ct)
            => DownloadPackageAsync(PackageUrl, targetPath, onStatus, ct);

        /// <summary>
        /// 下载联机模块发行包：先给每个候选源测速排序，再交给 <see cref="DownloadEngine"/> 做多源多分块下载。
        /// <para>
        /// 为什么不用 <c>ModGitHub.GetFileAsync</c>：它是「直连优先、失败才换镜像」的单连接流式下载，
        /// 直连能连上但只有 24 KB/s 时永远等不到失败，整包要拖 20 分钟以上；
        /// 而且它的候选顺序固定，无法感知当天哪个镜像还活着。
        /// </para>
        /// </summary>
        private static async Task DownloadPackageAsync(string zipUrl, string zipPath, Action<string> onStatus, CancellationToken ct)
        {
            onStatus($"正在探测联机模块下载源（EasyTier {Version}）…");
            IReadOnlyList<string> sources = await RankSourcesAsync(zipUrl, onStatus, ct).ConfigureAwait(false);

            var request = new DownloadFileRequest
            {
                Sources = sources,
                LocalPath = zipPath
            };
            var options = new DownloadOptions
            {
                // 并发档位沿用「设置 → 下载」里的全局值，避免联机模块自造第二套并发口径
                MaxConcurrentChunks = ModNet.NetTaskThreadLimit,
                SpeedLimitHigh = ModNet.NetTaskSpeedLimitHigh,
                // 默认的不分段关键字里有 "github.com"，而镜像地址形如
                // https://gh-proxy.com/https://github.com/... 同样含这串字，会把所有镜像一起禁掉分段。
                // 这里去掉它：实测 GitHub 与 gh-proxy 均支持 Range。
                NoSplitHostKeywords = new[] { "pcl2-server", "meloong.com", "bmclapi", "optifine.net", "momot.rs" }
            };

            var stopwatch = Stopwatch.StartNew();
            int lastPct = -10;
            var progress = new DirectProgress<DownloadProgress>(p =>
            {
                double seconds = Math.Max(0.5, stopwatch.Elapsed.TotalSeconds);
                if (p.TotalBytesExpected > 0)
                {
                    int pct = (int)(p.TotalBytesDone * 100 / p.TotalBytesExpected);
                    if (p.TotalBytesDone >= p.TotalBytesExpected)
                    {
                        onStatus($"正在下载联机模块 100%（{p.TotalBytesExpected / 1048576.0:0.0} MB，收尾中）");
                        return;
                    }
                    if (pct < lastPct + 5) return;
                    lastPct = pct;
                    onStatus($"正在下载联机模块 {pct}%（{p.TotalBytesDone / 1048576.0:0.0} / {p.TotalBytesExpected / 1048576.0:0.0} MB，"
                             + $"{p.Speed / 1024.0:0} KB/s，{p.ActiveChunks} 连接）");
                }
                else
                {
                    onStatus($"正在下载联机模块（已下载 {p.TotalBytesDone / 1048576.0:0.0} MB，{p.Speed / 1024.0:0} KB/s）");
                }
            });

            await new DownloadEngine().DownloadAsync(new[] { request }, options, progress, ct).ConfigureAwait(false);

            long size = new FileInfo(zipPath).Length;
            if (size < LinkMinBytes)
                throw new Exception($"下载的联机模块体积异常（{size / 1048576.0:0.0} MB）");
            if (size > LinkMaxBytes)
                throw new Exception($"下载的联机模块体积异常（{size / 1048576.0:0.0} MB）");
        }

        /// <summary>
        /// 给每个候选源并发拉一段首包测速，按实测吞吐降序返回；低于 <see cref="ProbeMinKbPerSecond"/> 的源
        /// 直接淘汰。全部失败时退回原始候选顺序，交给下载引擎自己兜底（引擎还有首包对冲与死源禁用）。
        /// </summary>
        private static async Task<IReadOnlyList<string>> RankSourcesAsync(string zipUrl, Action<string> onStatus, CancellationToken ct)
        {
            var candidates = DownloadPrefixes.Select(prefix => prefix + zipUrl).ToList();
            var probes = await Task.WhenAll(candidates.Select(url => ProbeSourceAsync(url, ct)))
                .ConfigureAwait(false);
            var usable = probes
                .Where(p => p.KbPerSecond >= ProbeMinKbPerSecond)
                .OrderByDescending(p => p.KbPerSecond)
                .ToList();

            if (usable.Count == 0)
            {
                onStatus("下载源测速全部超时，改为逐个尝试…");
                return candidates;
            }

            onStatus("下载源测速：" + string.Join("、", usable.Select(p =>
                $"{DescribeSource(p.Url)} {p.KbPerSecond:0} KB/s")));
            return usable.Select(p => p.Url).ToList();
        }

        private static string DescribeSource(string url)
        {
            foreach (string prefix in DownloadPrefixes)
            {
                if (prefix.Length > 0 && url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return prefix.TrimEnd('/');
            }
            return "GitHub 直连";
        }

        private static readonly HttpClient ProbeClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };

        private static async Task<(string Url, double KbPerSecond)> ProbeSourceAsync(string url, CancellationToken ct)
        {
            var stopwatch = Stopwatch.StartNew();
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(ProbeTimeoutMs);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", "PCL2/pcl-next");
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, ProbeBytes - 1);
                using var response = await ProbeClient
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return (url, 0);
                using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                var buffer = new byte[64 * 1024];
                long received = 0;
                while (received < ProbeBytes)
                {
                    int want = (int)Math.Min(buffer.Length, ProbeBytes - received);
                    int count = await stream.ReadAsync(buffer.AsMemory(0, want), cts.Token).ConfigureAwait(false);
                    if (count <= 0) break;
                    received += count;
                }
                double seconds = Math.Max(0.2, stopwatch.Elapsed.TotalSeconds);
                return (url, received / 1024.0 / seconds);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return (url, 0);
            }
        }

        /// <summary>同步回调的 <see cref="IProgress{T}"/>：<see cref="Progress{T}"/> 会把每次回调异步投递到线程池，
        /// 50 ms 一次的进度上报会积压出乱序文案；这里直接在引擎调度线程执行，状态文案本身已由 UI 层切回主线程。</summary>
        private sealed class DirectProgress<T> : IProgress<T>
        {
            private readonly Action<T> _handler;
            public DirectProgress(Action<T> handler) => _handler = handler;
            public void Report(T value) => _handler(value);
        }

        #endregion

        #region 进程

        private static Process _process;

        /// <summary>最近一次「意外」退出的退出码（主动 Stop 不会更新）。</summary>
        public static int LastExitCode { get; private set; } = int.MinValue;

        /// <summary>最近一次意外退出前的错误输出尾部（诊断用，通常就是 Rust panic 或 failed to listen）。</summary>
        public static string LastExitTail { get; private set; } = "";

        /// <summary>联机模块进程意外退出（参数：退出码、错误输出尾部）。主动 Stop 不触发。</summary>
        public static event Action<int, string> ProcessExited;

        /// <summary>主动停机的标志：避免把自己 Kill 出来的 Exited 当成「意外退出」去触发重启。</summary>
        private static volatile bool _intentionalStop;

        /// <summary>错误输出环形缓冲（保持最近 40 行，进程退出时随事件带出去）。</summary>
        private static readonly Queue<string> _errorTail = new Queue<string>();

        /// <summary>联机模块进程是否在运行。</summary>
        public static bool IsRunning
        {
            get
            {
                try { return _process is not null && !_process.HasExited; }
                catch { return false; }
            }
        }

        /// <summary>启动联机模块（EasyTier 核心进程）。</summary>
        public static void Launch(IEnumerable<string> arguments)
        {
            Stop();
            if (!IsReady)
                throw new Exception("联机模块尚未安装完成");
            _intentionalStop = false;
            lock (_errorTail)
            {
                _errorTail.Clear();
            }
            ProcessStartInfo info = new ProcessStartInfo(CorePath)
            {
                WorkingDirectory = RootDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (string arg in arguments)
                info.ArgumentList.Add(arg);
            Process process = new Process { StartInfo = info, EnableRaisingEvents = true };
            // 联机设置 → 是否把联机模块的普通输出写进启动器日志（错误行始终记录）
            bool logOutput = Settings.Get<bool>("LinkEnableCliOutput");
            process.OutputDataReceived += (_, e) =>
            {
                if (logOutput && !string.IsNullOrWhiteSpace(e.Data))
                    Logger.Info("[联机] " + e.Data.Trim());
            };
            process.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data))
                    return;
                lock (_errorTail)
                {
                    _errorTail.Enqueue(e.Data.Trim());
                    while (_errorTail.Count > 40)
                        _errorTail.Dequeue();
                }
                Logger.Warn("[联机] " + e.Data.Trim());
            };
            // 联机模块进程什么时候死的，必须留下证据：此前进程被外部结束（杀软/另一个启动器/
            // 自身 panic）时，房间界面只会变成「延迟 —、成员空、RPC 拒绝连接」，
            // 日志里连退出码都没有，只能猜。这里把退出码和错误输出尾部一起记下来。
            process.Exited += (_, __) =>
            {
                int code = -1;
                try { code = process.ExitCode; } catch { /* 拿不到就按 -1 */ }
                string tail;
                lock (_errorTail)
                {
                    tail = string.Join(Environment.NewLine, _errorTail);
                }
                LastExitCode = code;
                LastExitTail = tail;
                if (_intentionalStop)
                    return;
                Logger.Warn($"联机模块意外退出（退出码 {code}）" +
                            (string.IsNullOrWhiteSpace(tail) ? "" : "：" + tail));
                try { ProcessExited?.Invoke(code, tail); }
                catch (Exception ex) { Logger.Warn(ex, "联机模块退出回调失败"); }
            };
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;
            Logger.Info($"已启动联机模块，PID {process.Id}，参数：{string.Join(" ", arguments)}");
        }

        /// <summary>停止联机模块。</summary>
        public static void Stop()
        {
            _intentionalStop = true;
            Process process = _process;
            _process = null;
            if (process is null)
            {
                // 手上没进程也要扫一遍：启动器上次被强杀时 Stop 根本没跑，残留进程还在占端口
                KillOrphanCores();
                return;
            }
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(true);
                    process.WaitForExit(3000);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "停止联机模块失败");
            }
            Logger.Info("联机模块已停止");
            KillOrphanCores();
        }

        /// <summary>
        /// 清理本启动器自己留下的联机模块残留进程。
        /// 启动器被强制结束（任务管理器、崩溃、调试器停止）时 Stop 来不及跑，
        /// 残留的 easytier-core 会一直占着 listeners / rpc-portal / 协议端口，
        /// 下次建房一启动就 failed to listen（os error 10048）。
        /// <para>
        /// <b>只能按「父子关系」判残留，不能按「可执行文件路径」判</b>：同一台机器上同时开着
        /// 多个启动器实例（本地建房 + 本地加入、或多开测试）时，它们的 core 是同一个文件。
        /// 2026-11-27 实测事故：按路径清理会让两个实例互相把对方的 core 当残留杀掉，形成
        /// 4 秒一次的互杀循环（core 存活约 2 s、退出码 -1、stderr 为空），加入侧
        /// 「127.0.0.1:本地端口 → 房主 overlay:协议端口」的转发永远等不到房主应答，
        /// 10 秒后表现为 <c>ConnectionReset</c> / 「你的网络环境不佳」。
        /// </para>
        /// </summary>
        private static void KillOrphanCores()
        {
            int selfPid = Environment.ProcessId;
            Dictionary<int, (int ParentId, string Name)> tree = SnapshotProcessTree();
            foreach (Process process in Process.GetProcessesByName("easytier-core"))
            {
                try
                {
                    string path = process.MainModule?.FileName;
                    if (string.IsNullOrEmpty(path)) continue;
                    if (!string.Equals(Path.GetFullPath(path), Path.GetFullPath(CorePath), StringComparison.OrdinalIgnoreCase)) continue;
                    // 父进程还活着、且是一个正开着的 PCL 启动器 → 这台 core 有主，跳过
                    if (tree.TryGetValue(process.Id, out var selfEntry) &&
                        selfEntry.ParentId > 0 && selfEntry.ParentId != selfPid &&
                        tree.TryGetValue(selfEntry.ParentId, out var parentEntry) &&
                        IsLauncherProcessName(parentEntry.Name))
                    {
                        continue;
                    }
                    process.Kill(true);
                    process.WaitForExit(2000);
                    Logger.Info($"已清理残留联机模块进程 PID {process.Id}");
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "清理残留联机模块进程失败");
                }
            }
        }

        #region 进程父子关系（Toolhelp32）

        /// <summary>Toolhelp32 快照标志：包含所有进程。</summary>
        private const uint Th32csSnapProcess = 0x00000002;

        /// <summary><c>PROCESSENTRY32W</c> 的托管映射；x64 下大小为 568 字节，字段顺序不可改。</summary>
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

        [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32First(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool Process32Next(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr handle);

        /// <summary>枚举「进程 ID → (父进程 ID, 可执行文件名)」，一次快照拿到全表。</summary>
        internal static Dictionary<int, (int ParentId, string Name)> SnapshotProcessTree()
        {
            Dictionary<int, (int ParentId, string Name)> map = new Dictionary<int, (int, string)>();
            if (!OperatingSystem.IsWindows())
                return map;
            IntPtr snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
            if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
                return map;
            try
            {
                ProcessEntry32 entry = new ProcessEntry32();
                entry.dwSize = (uint)Marshal.SizeOf(typeof(ProcessEntry32));
                if (!Process32First(snapshot, ref entry))
                    return map;
                do
                {
                    map[(int)entry.th32ProcessID] = ((int)entry.th32ParentProcessID, entry.szExeFile ?? "");
                    entry.dwSize = (uint)Marshal.SizeOf(typeof(ProcessEntry32));
                }
                while (Process32Next(snapshot, ref entry));
            }
            finally
            {
                CloseHandle(snapshot);
            }
            return map;
        }

        /// <summary>可执行文件名是否属于 PCL 启动器（多文件版、单文件版及各种改名产物都算）。</summary>
        internal static bool IsLauncherProcessName(string name)
        {
            string file = (name ?? "").Trim().ToLowerInvariant();
            if (file.EndsWith(".exe", StringComparison.Ordinal))
                file = file.Substring(0, file.Length - 4);
            if (string.IsNullOrEmpty(file))
                return false;
            return file.StartsWith("pcl-next", StringComparison.Ordinal)
                || file.StartsWith("pclnext", StringComparison.Ordinal)
                || file.StartsWith("pcl-2", StringComparison.Ordinal);
        }

        #endregion

        #endregion

        #region 状态查询

        /// <summary>下一次 <see cref="FindFreePort"/> 从哪里开始找（避免连续多次调用都返回同一个端口）。</summary>
        private static int _nextPortCandidate = 30000;

        /// <summary>
        /// 获取一个本地空闲端口。
        /// <para>
        /// 一次建房要占三个端口（Scaffolding 协议服务、EasyTier 的 <c>--rpc-portal</c>、<c>--listeners</c>），
        /// 三次连续调用必须拿到三个不同的号码：探测时绑一下就立刻释放，不记住上次结果的话
        /// 每次都会返回同一个「当前最小空闲端口」，EasyTier 起来就会撞 10048（套接字地址只允许使用一次）。
        /// </para>
        /// </summary>
        public static int FindFreePort(int start = 0)
        {
            // 联机设置里的「端口起点」：防火墙 / 路由器映射只放行了某段端口时，让用户把起点改到那一段
            int basePort = start > 0 ? start : PortStartFromSettings();
            int candidate = Math.Max(Math.Max(1024, basePort), _nextPortCandidate);
            for (int attempt = 0; attempt < 30000; attempt++)
            {
                if (candidate >= 65000)
                    candidate = basePort;
                if (IsPortFree(candidate))
                {
                    _nextPortCandidate = candidate + 1;
                    return candidate;
                }
                candidate++;
            }
            throw new Exception("找不到空闲的 TCP/UDP 端口");
        }

        /// <summary>联机设置里的端口起点（默认 30000），越界时回落到默认值。</summary>
        public static int PortStartFromSettings()
        {
            int configured = Settings.Get<int>("LinkPortStart");
            return configured >= 1025 && configured <= 65000 ? configured : 30000;
        }

        /// <summary>端口是否同时可绑 TCP 与 UDP（EasyTier 的 listeners 两条都用）。</summary>
        private static bool IsPortFree(int port)
        {
            try
            {
                using System.Net.Sockets.TcpListener listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, port);
                listener.Start();
                listener.Stop();
            }
            catch
            {
                return false;
            }
            try
            {
                using (System.Net.Sockets.UdpClient udp = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Any, port)))
                {
                    // 仅探测能否绑定
                }
            }
            catch
            {
                return false;
            }
            // 别人可能只占着 127.0.0.1（EasyTier 的 --rpc-portal 就是这样），
            // 它带 SO_REUSEADDR 时 0.0.0.0 仍能绑上，所以回环地址要单独再探一次。
            try
            {
                using System.Net.Sockets.TcpListener loopback = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
                loopback.Start();
                loopback.Stop();
            }
            catch
            {
                return false;
            }
            return true;
        }

        /// <summary>
        /// 查询本机实例是否已经在跑（easytier-cli node 成功返回即为真）。
        /// </summary>
        public static async Task<bool> IsNodeAliveAsync(int rpcPort, CancellationToken ct)
        {
            JToken output = await RunCliAsync(rpcPort, new[] { "node" }, ct).ConfigureAwait(false);
            return output is not null;
        }

        /// <summary>
        /// 查询已连接的远端 peer 数量（不含本机自身节点；拿不到时返回 -1）。
        /// </summary>
        public static async Task<int> GetPeerCountAsync(int rpcPort, CancellationToken ct)
        {
            JToken output = await RunCliAsync(rpcPort, new[] { "peer", "list" }, ct).ConfigureAwait(false);
            if (output is null)
                return -1;
            JArray list = null;
            if (output is JArray array)
                list = array;
            else if (output is JObject obj)
            {
                foreach (string key in new[] { "peers", "items", "data" })
                {
                    if (obj[key] is JArray inner)
                    {
                        list = inner;
                        break;
                    }
                }
            }
            if (list is null)
                return -1;
            int remote = 0;
            foreach (JToken item in list)
            {
                // 公共节点也是 peer 条目（hostname 形如 PublicServer_xxx），不能算成房间成员
                if (IsInfrastructurePeer(item))
                    continue;
                string cost = item["cost"]?.ToString() ?? "";
                if (!cost.Equals("Local", StringComparison.OrdinalIgnoreCase))
                    remote++;
            }
            return remote;
        }

        /// <summary>peer 条目是不是公共共享节点（EasyTier 用 <c>PublicServer_</c> 前缀标记）。</summary>
        private static bool IsInfrastructurePeer(JToken item)
        {
            string hostname = item["hostname"]?.ToString() ?? "";
            return hostname.StartsWith("PublicServer", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 是否已接上任意公共节点（中转可达性判据）。
        /// <para>注意不能拿 <see cref="GetPeerCountAsync"/> 当代理：那玩意儿已经把公共节点过滤掉了，
        /// 过滤后房主刚建好房时人数必然为 0，会误报「没连上公共节点」。</para>
        /// </summary>
        public static async Task<bool> HasInfrastructurePeerAsync(int rpcPort, CancellationToken ct)
        {
            JToken output = await RunCliAsync(rpcPort, new[] { "peer", "list" }, ct).ConfigureAwait(false);
            JArray list = ExtractPeerArray(output);
            if (list is null)
                return false;
            foreach (JToken item in list)
            {
                if (IsInfrastructurePeer(item))
                    return true;
            }
            return false;
        }

        /// <summary>overlay 里的一个远端节点（不含公共共享节点）。</summary>
        public sealed class PeerNode
        {
            public string Ip { get; init; } = "";
            public string Hostname { get; init; } = "";
            public int PingMs { get; init; } = -1;
            /// <summary>EasyTier 给出的路径代价：p2p（直连）/ relay(n)（经中继转发 n 跳）/ Local（本机）。</summary>
            public string Cost { get; init; } = "";
            /// <summary>是否本机自身节点（成本为 Local）。</summary>
            public bool IsLocal { get; init; }
            /// <summary>是否 P2P 直连（最快，不经公共中继的带宽限制）。</summary>
            public bool IsDirect => Cost.StartsWith("p2p", StringComparison.OrdinalIgnoreCase);
            /// <summary>是否经中继转发（relay(n)）。</summary>
            public bool IsRelayed => Cost.StartsWith("relay", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 读取 overlay 成员列表（IP、主机名、延迟），已剔除公共共享节点。
        /// 用于房间卡片把「只在网络层、没走大厅协议」的加入者（例如 CLI）也列出来。
        /// </summary>
        public static async Task<List<PeerNode>> GetPeerNodesAsync(int rpcPort, CancellationToken ct)
        {
            JToken output = await RunCliAsync(rpcPort, new[] { "peer", "list" }, ct).ConfigureAwait(false);
            JArray list = ExtractPeerArray(output);
            List<PeerNode> nodes = new List<PeerNode>();
            if (list is null)
                return nodes;
            foreach (JToken item in list)
            {
                if (IsInfrastructurePeer(item))
                    continue;
                string ip = item["ipv4"]?.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(ip))
                    continue;
                string cost = item["cost"]?.ToString() ?? "";
                nodes.Add(new PeerNode
                {
                    Ip = ip,
                    Hostname = item["hostname"]?.ToString() ?? "",
                    PingMs = ParseLatency(item),
                    Cost = cost,
                    IsLocal = cost.Equals("Local", StringComparison.OrdinalIgnoreCase)
                });
            }
            return nodes;
        }

        /// <summary>
        /// 读取 peer 列表里的延迟表（`IP → 毫秒`），用于房间卡片展示成员延迟。
        /// 拿不到延迟的节点不会出现在表里（调用方按「未知」处理）。
        /// </summary>
        public static async Task<Dictionary<string, int>> GetPeerLatencyAsync(int rpcPort, CancellationToken ct)
        {
            Dictionary<string, int> table = new Dictionary<string, int>();
            foreach (PeerNode node in await GetPeerNodesAsync(rpcPort, ct).ConfigureAwait(false))
            {
                if (node.PingMs >= 0)
                    table[node.Ip] = node.PingMs;
            }
            return table;
        }

        /// <summary>从 peer 条目里取延迟（不同版本字段名略有差异，按优先级尝试）。</summary>
        private static int ParseLatency(JToken item)
        {
            foreach (string key in new[] { "lat_ms", "latency_ms", "latency", "lat_ms_avg" })
            {
                JToken token = item[key];
                if (token is null)
                    continue;
                try
                {
                    return (int)Math.Round(token.ToObject<double>());
                }
                catch
                {
                    // 字段格式不认识，继续试下一个
                }
            }
            return -1;
        }

        /// <summary>
        /// 在已运行的实例上追加一条端口转发（联机模块启动后才知道目标端口时用）。
        /// </summary>
        /// <param name="rpcPort">本机 EasyTier 的 RPC 端口。</param>
        /// <param name="protocol">tcp / udp。</param>
        /// <param name="localPort">本机监听端口。</param>
        /// <param name="remoteIp">对端 overlay 地址。</param>
        /// <param name="remotePort">对端端口。</param>
        public static async Task AddPortForwardAsync(int rpcPort, string protocol, int localPort, string remoteIp, int remotePort, CancellationToken ct)
        {
            string text = await RunCliTextAsync(rpcPort, new[]
            {
                "port-forward", "add", protocol,
                $"127.0.0.1:{localPort}", $"{remoteIp}:{remotePort}"
            }, ct).ConfigureAwait(false);
            if (text is null)
                throw new Exception($"向联机模块追加 {protocol} 端口转发失败（{localPort} → {remoteIp}:{remotePort}）");
            Logger.Info($"联机：已追加端口转发 {protocol} 127.0.0.1:{localPort} → {remoteIp}:{remotePort}");
        }

        /// <summary>
        /// 在已运行的实例上追加一条「所有网卡」的端口转发（对方大厅的 UDP 广播需要）。
        /// </summary>
        public static async Task AddPortForwardAnyAsync(int rpcPort, string protocol, int localPort, string remoteIp, int remotePort, CancellationToken ct)
        {
            string text = await RunCliTextAsync(rpcPort, new[]
            {
                "port-forward", "add", protocol,
                $"[::]:{localPort}", $"{remoteIp}:{remotePort}"
            }, ct).ConfigureAwait(false);
            if (text is null)
                throw new Exception($"向联机模块追加 {protocol} 端口转发失败（[::]:{localPort} → {remoteIp}:{remotePort}）");
        }

        /// <summary>
        /// 在 peer 列表里找房主（主机名以给定前缀开头，后缀就是它的 Scaffolding 端口），
        /// 返回对端 overlay 地址和端口。pcl-next 自研大厅用 <c>pclnext-mc-server-</c>，
        /// PCL2-CE 大厅用 <c>scaffolding-mc-server-</c>，两边互不误认。
        /// </summary>
        /// <param name="rpcPort">本机 EasyTier 的 RPC 端口。</param>
        /// <param name="hostnamePrefix">要匹配的主机名前缀；为空时默认按 PCL2-CE 的前缀找。</param>
        /// <param name="ct">取消令牌。</param>
        public static async Task<(string Ip, int ScaffoldPort)?> FindScaffoldHostAsync(int rpcPort, CancellationToken ct, string hostnamePrefix = null)
        {
            string prefix = string.IsNullOrEmpty(hostnamePrefix) ? ModLinkScaffold.HostnamePrefix : hostnamePrefix;
            JToken output = await RunCliAsync(rpcPort, new[] { "peer", "list" }, ct).ConfigureAwait(false);
            JArray list = ExtractPeerArray(output);
            if (list is null)
                return null;
            foreach (JToken item in list)
            {
                string hostname = item["hostname"]?.ToString() ?? "";
                if (!hostname.StartsWith(prefix, StringComparison.Ordinal))
                    continue;
                string ip = item["ipv4"]?.ToString() ?? "";
                if (string.IsNullOrWhiteSpace(ip))
                    continue;
                string portText = hostname.Substring(prefix.Length);
                if (!int.TryParse(portText, out int scaffoldPort) || scaffoldPort <= 0 || scaffoldPort > 65535)
                    continue;
                // 太早连上的节点可能是旧连接残留，ping 都没通就先不算
                string cost = item["cost"]?.ToString() ?? "";
                if (!cost.Equals("Local", StringComparison.OrdinalIgnoreCase) && cost.Length == 0)
                    continue;
                Logger.Info($"联机：找到房主 {ip}:{scaffoldPort}（主机名 {hostname}）");
                return (ip, scaffoldPort);
            }
            return null;
        }

        private static JArray ExtractPeerArray(JToken output)
        {
            if (output is null)
                return null;
            if (output is JArray array)
                return array;
            if (output is JObject obj)
            {
                foreach (string key in new[] { "peers", "items", "data" })
                {
                    if (obj[key] is JArray inner)
                        return inner;
                }
            }
            return null;
        }

        private static async Task<JToken> RunCliAsync(int rpcPort, string[] command, CancellationToken ct)
        {
            string text = await RunCliTextAsync(rpcPort, command, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
                return null;
            try
            {
                return JToken.Parse(text);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机模块返回的内容不是有效 JSON");
                return null;
            }
        }

        /// <summary>执行一次 easytier-cli 并返回原始输出；失败返回 null。</summary>
        private static async Task<string> RunCliTextAsync(int rpcPort, string[] command, CancellationToken ct)
        {
            if (!File.Exists(CliPath))
                return null;
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(CliPath)
                {
                    WorkingDirectory = RootDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                foreach (string arg in new[] { "-p", $"127.0.0.1:{rpcPort}", "-o", "json" })
                    info.ArgumentList.Add(arg);
                foreach (string arg in command)
                    info.ArgumentList.Add(arg);
                using Process process = new Process { StartInfo = info };
                process.Start();
                using CancellationTokenSource timeout = new CancellationTokenSource(5000);
                using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                Task<string> readTask = process.StandardOutput.ReadToEndAsync(linked.Token);
                Task<string> errorTask = process.StandardError.ReadToEndAsync(linked.Token);
                await process.WaitForExitAsync(linked.Token).ConfigureAwait(false);
                string text = await readTask.ConfigureAwait(false);
                string errorText = await errorTask.ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(errorText))
                    Logger.Warn("联机模块命令输出：" + errorText.Trim());
                return text;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return null; // CLI 超时，视为暂时拿不到状态
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "执行联机模块命令失败");
                return null;
            }
        }

        #endregion

    }
}
