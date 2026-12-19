using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MeloongCore;
using Newtonsoft.Json.Linq;

namespace PCL
{

    /// <summary>
    /// 联机导入包的分发与导入。
    /// <para>
    /// 口径（2026-11-21 用户裁决）：房主**只把整包发出去**，不做资源清单增量、不做官方源反查、
    /// 不做逐文件传输与授权；成员拿到 <c>.pcln</c> 后直接走 PCL 现成的导入包安装流程。
    /// </para>
    /// <para>
    /// 传输仍然只有一条路：房主侧一个**只读单文件**直传端口（<see cref="ModLinkTransfer"/>），
    /// 成员整包拉一次、校验一次 SHA256 就算完。房主不参与任何文件级协商。
    /// </para>
    /// </summary>
    public static class ModLinkPack
    {

        #region 常量与状态

        /// <summary>下载落点：<c>PCL\Link\Downloads</c>。</summary>
        public static string DownloadFolder => ModBase.PathTemp + @"Link\Downloads\";

        /// <summary>成员侧联机包同步状态（上报给房主，用于成员详情里的「Mod 同步」）。</summary>
        public static string MemberPackState { get; private set; } = "未开始";
        /// <summary>成员侧联机包同步进度（0-100）；-1 表示没有进行中的传输。</summary>
        public static int MemberPackPercent { get; private set; } = -1;
        /// <summary>成员侧联机包大小（字节）；0 表示还没拿到。</summary>
        public static long MemberPackSize { get; private set; }

        /// <summary>房主还没放出联机包：属于正常等待状态，不是同步失败。</summary>
        public sealed class HostPackNotReadyException : Exception
        {
            public HostPackNotReadyException(string message) : base(message) { }
        }

        /// <summary>已经有一条联机包同步流程在跑（下载或导入），避免重复点击导致两次导入。</summary>
        public sealed class PackSyncBusyException : Exception
        {
            public PackSyncBusyException(string message) : base(message) { }
        }

        private static int _syncBusy;

        /// <summary>是否有联机包下载 / 导入流程正在进行。</summary>
        public static bool IsSyncing => Volatile.Read(ref _syncBusy) != 0;

        /// <summary>本次大厅里是否已经成功下载并交给过导入流程。</summary>
        public static bool HasSyncedPackage =>
            MemberPackState == "已交给导入安装" || MemberPackState == "已导入";

        /// <summary>房主侧联机包是否可用；不可用时给出普通提示文案。</summary>
        public static bool TryGetWaitMessage(out string message)
        {
            LinkPackInfo info = ModLinkSession.GetHostPackInfo();
            if (info is not null && info.Available)
            {
                message = "";
                return false;
            }
            message = BuildWaitMessage(info);
            return true;
        }

        private static string BuildWaitMessage(LinkPackInfo info)
        {
            return info is null || string.IsNullOrEmpty(info.State)
                ? "房主还没有放出联机包（房主要先启动游戏、开局域网，并等包生成完）"
                : "房主侧联机包未就绪：" + info.State;
        }

        /// <summary>协议里给出的相对路径前缀。</summary>
        private const string PackagePrefix = "package/";

        private static readonly object Lock = new object();
        private static ModLinkTransfer.Server _server;
        private static string _hostPath = "";
        private static string _folderBeforeLobby = "";

        /// <summary>房主侧包是否已放出来（可被成员下载）。</summary>
        public static bool HostPackageReady
        {
            get
            {
                lock (Lock)
                    return _server is not null && !string.IsNullOrEmpty(_hostPath);
            }
        }

        #endregion

        #region 房主侧

        /// <summary>
        /// 把生成的 <c>.pcln</c> 放出来：起一个只读单文件直传服务，并把元信息登记到协议服务。
        /// SHA256 在后台算（大包要几秒到几十秒），算完才登记，避免成员拿到错的校验值。
        /// </summary>
        public static void PublishHostPackage(string path)
        {
            if (!ModLinkSession.IsHost || string.IsNullOrEmpty(path) || !File.Exists(path))
                return;
            _ = Task.Run(() =>
            {
                try
                {
                    ModLinkSession.PublishHostPackageInfo("", 0, "", 0, "联机包已生成，正在计算校验值并放出…");
                    string sha = ComputeSha256(path);
                    long size = new FileInfo(path).Length;
                    string name = Path.GetFileName(path);
                    lock (Lock)
                    {
                        _server?.Dispose();
                        _server = null;
                        _server = new ModLinkTransfer.Server(ModLinkTransfer.DefaultPort,
                            new[] { (PackagePrefix + name, path) });
                        _server.Start();
                        _hostPath = path;
                    }
                    ModLinkSession.PublishHostPackageInfo(name, size, sha, ModLinkTransfer.DefaultPort);
                    Logger.Info($"联机：联机包已放出 {name}（{size / 1024d / 1024d:0.0} MB，端口 {ModLinkTransfer.DefaultPort}）");
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "联机：放出联机包失败");
                    ModLinkSession.PublishHostPackageInfo("", 0, "", 0,
                        "房主放出联机包失败：" + ex.Message + "（端口 25566 可能被占用）");
                    ModBase.RunInUi(() => ModMain.Hint("联机包无法放出：" + ex.Message + "（端口 25566 可能被占用）",
                        ModMain.HintType.Red));
                }
            });
        }

        /// <summary>停掉房主的只读直传服务。</summary>
        public static void StopHostPackage()
        {
            lock (Lock)
            {
                try { _server?.Dispose(); } catch { /* 忽略 */ }
                _server = null;
                _hostPath = "";
            }
        }

        #endregion

        #region 加入侧

        /// <summary>
        /// 从房主整包下载一次：只要元信息说的那一个文件，不列目录、不逐文件协商。
        /// </summary>
        /// <param name="progress">0-1 进度。</param>
        public static async Task<string> DownloadAsync(IProgress<double> progress = null, CancellationToken ct = default)
        {
            LinkPackInfo info = ModLinkSession.GetHostPackInfo();
            if (info is null || !info.Available)
                throw new HostPackNotReadyException(BuildWaitMessage(info));
            if (string.IsNullOrEmpty(info.Sha256) || info.Port <= 0 || string.IsNullOrEmpty(info.Name))
                throw new Exception("房主给的联机包信息不完整，请让房主重发一次");
            string hostIp = ModLinkSession.HostOverlayIp;
            if (string.IsNullOrEmpty(hostIp))
                throw new Exception("还没有连上房主，拿不到 overlay 地址");
            // no-tun 模式下直连 10.x 会超时，联机包直传口也走一条 port-forward 才通
            string endpoint = await ModLinkSession.EnsureHostPackEndpointAsync(info.Port, ct).ConfigureAwait(false);
            Directory.CreateDirectory(DownloadFolder);
            string destination = Path.Combine(DownloadFolder, info.Name);
            Logger.Info($"联机：开始下载联机包 {info.Name}（{info.Size / 1024d / 1024d:0.0} MB）");
            await ModLinkTransfer.DownloadFileAsync($"{endpoint}", PackagePrefix + info.Name, destination,
                info.Sha256, progress, ct).ConfigureAwait(false);
            Logger.Info($"联机：联机包下载完成 {destination}");
            return destination;
        }

        #endregion

        #region 导入（走正常导入逻辑）

        /// <summary>
        /// 进入大厅：把「当前版本文件夹」切到联机实例根，并把该根登记进版本文件夹列表。
        /// <para>
        /// 成员在整段大厅期间就停在这个文件夹里——下载来的联机包直接装进它的 <c>versions</c>，
        /// 装完立刻能在这里看到、选中、启动；退房时由 <see cref="OnLobbyLeave"/> 还原。
        /// </para>
        /// </summary>
        public static void EnterLobby()
        {
            if (string.IsNullOrEmpty(_folderBeforeLobby))
                _folderBeforeLobby = ModMinecraft.McFolderSelected;
            string linkRoot = PathUtils.AddSlashSuffix(ModLinkRuntime.InstancesRoot);
            try
            {
                Directory.CreateDirectory(linkRoot);
                Directory.CreateDirectory(linkRoot + "versions");
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：创建联机实例目录失败");
                return;
            }
            // 登记到 LaunchFolders：没这一条，版本文件夹列表里不会出现它，实例也扫不出来
            try
            {
                string folders = Settings.Get<string>("LaunchFolders") ?? "";
                bool registered = false;
                foreach (string item in folders.Split('|', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!item.Contains('>'))
                        continue;
                    string[] parts = item.Split('>');
                    if (parts.Length >= 2 && PathUtils.IsSame(parts[1], linkRoot))
                    {
                        registered = true;
                        break;
                    }
                }
                if (!registered)
                {
                    folders = (folders.TrimEnd('|') + (folders.EndsWith("|") || string.IsNullOrEmpty(folders) ? "" : "|")
                               + "联机实例>" + linkRoot).TrimStart('|');
                    Settings.Set("LaunchFolders", folders);
                    Logger.Info($"联机：已把联机实例目录登记为版本文件夹 {linkRoot}");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：登记联机实例目录失败");
            }
            try
            {
                if (!PathUtils.IsSame(ModMinecraft.McFolderSelected, linkRoot))
                {
                    ModMinecraft.McFolderSelected = linkRoot;
                    ModMinecraft.McFolderListLoader.Start(IsForceRestart: true);
                    Logger.Info("联机：当前版本文件夹已切到联机实例目录");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：切换版本文件夹失败");
            }
        }

        /// <summary>
        /// 用 PCL 现成的「导入包」安装流程把这个包装成实例，落在联机实例根
        /// （<see cref="ModLinkRuntime.InstancesRoot"/> 下的 <c>versions</c>）。
        /// </summary>
        public static ModLoader.LoaderCombo<string> ImportPackage(string packagePath)
        {
            if (string.IsNullOrEmpty(packagePath) || !File.Exists(packagePath))
                throw new ArgumentException("联机包不存在：" + packagePath);
            string name = ReadPackName(packagePath);
            if (string.IsNullOrWhiteSpace(name))
                name = Path.GetFileNameWithoutExtension(packagePath);
            EnterLobby();
            // 同一实例的导入任务还在任务栏里（进行中或已完成）时，ModpackInstall 会因重名直接抛
            // OperationCanceledException；对成员来说这不是失败，直接沿用已有导入任务即可，
            // 否则重复点一次「下载并导入」就会把状态误标成「同步失败」。
            string loaderName = "导入包重新安装：" + name + " ";
            foreach (ModLoader.LoaderBase existing in ModLoader.LoaderTaskbar)
            {
                if ((existing?.Name ?? "") == loaderName && existing is ModLoader.LoaderCombo<string> combo)
                {
                    Logger.Info($"联机：联机包实例「{name}」已在安装或已导入，跳过重复导入");
                    return combo;
                }
            }
            ModLoader.LoaderCombo<string> loader = ModModpack.ModpackInstall(packagePath, name);
            Logger.Info($"联机：已按正常导入逻辑安装联机包 {Path.GetFileName(packagePath)} → " +
                        $"{ModLinkRuntime.InstancesRoot}versions\\{name}");
            return loader;
        }

        /// <summary>成员侧一条龙：整包下载 → 交给正常导入流程。返回下载到的包路径。</summary>
        public static async Task<string> DownloadAndImportAsync(IProgress<double> progress, Action<string> stage,
            CancellationToken ct = default)
        {
            static void SetState(string text, int percent)
            {
                MemberPackState = text;
                MemberPackPercent = percent;
            }
            if (Interlocked.CompareExchange(ref _syncBusy, 1, 0) != 0)
                throw new PackSyncBusyException("联机包正在下载或导入，请稍候");
            try
            {
                if (MemberPackState == "已交给导入安装" || MemberPackState == "已导入")
                {
                    stage?.Invoke("联机包已下载并导入，无需重复下载");
                    return null;
                }
                SetState("正在确认联机包", 0);
                stage?.Invoke("正在向房主确认联机包…");
                IProgress<double> relay = new Progress<double>(value =>
                {
                    MemberPackPercent = (int)Math.Round(value * 100);
                    progress?.Report(value);
                });
                try
                {
                    string path = await DownloadAsync(relay, ct).ConfigureAwait(false);
                    try { MemberPackSize = new FileInfo(path).Length; } catch { /* 忽略 */ }
                    SetState("下载完成，正在按导入包流程安装", 100);
                    stage?.Invoke("下载完成，正在按正常导入包流程安装…");
                    ImportPackage(path);
                    MemberPackState = "已交给导入安装";
                    return path;
                }
                catch (HostPackNotReadyException)
                {
                    // 等房主放出包是正常状态：不标「同步失败」，也不保留旧进度
                    MemberPackState = "等待房主放出联机包";
                    MemberPackPercent = -1;
                    throw;
                }
                catch
                {
                    MemberPackState = "同步失败";
                    MemberPackPercent = -1;
                    throw;
                }
            }
            finally
            {
                Interlocked.Exchange(ref _syncBusy, 0);
            }
        }

        /// <summary>读包里记录的实例名（Modrinth 清单的 <c>name</c>，或旧自建包的 <c>pcln-selfpack.json</c>）。</summary>
        public static string ReadPackName(string packagePath)
        {
            try
            {
                using ZipArchive archive = ZipFile.OpenRead(packagePath);
                ZipArchiveEntry entry = archive.GetEntry("modrinth.index.json") ?? archive.GetEntry("pcln-selfpack.json");
                if (entry is null)
                {
                    foreach (ZipArchiveEntry candidate in archive.Entries)
                    {
                        if (candidate.FullName.EndsWith("/pcln-selfpack.json", StringComparison.OrdinalIgnoreCase))
                        {
                            entry = candidate;
                            break;
                        }
                    }
                }
                if (entry is null)
                    return null;
                using StreamReader reader = new StreamReader(entry.Open(), Encoding.UTF8);
                JObject json = JObject.Parse(reader.ReadToEnd());
                return (string)json["name"];
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：读取联机包实例名失败");
                return null;
            }
        }

        #endregion

        #region 生命周期

        /// <summary>
        /// 退房时调用：停掉房主的包服务，并把「当前版本文件夹」还原成进房前的那个。
        /// 联机实例根里的实例本身不删（下次还能继续用、也能单人启动）。
        /// </summary>
        public static void OnLobbyLeave()
        {
            StopHostPackage();
            MemberPackState = "未开始";
            MemberPackPercent = -1;
            MemberPackSize = 0;
            if (string.IsNullOrEmpty(_folderBeforeLobby))
                return;
            string previous = _folderBeforeLobby;
            _folderBeforeLobby = "";
            try
            {
                ModMinecraft.McFolderSelected = previous;
                Logger.Info($"联机：版本文件夹已还原为 {previous}");
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：还原版本文件夹失败");
            }
        }

        #endregion

        #region 工具

        private static string ComputeSha256(string path)
        {
            using FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }

        #endregion

    }
}
