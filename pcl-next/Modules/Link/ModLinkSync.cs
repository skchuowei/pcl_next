using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MeloongCore;
using MeloongCore.Extensions;
using Newtonsoft.Json;

namespace PCL
{

    /// <summary>
    /// 联机资源对比（阶段 1：纯本地扫描 + 清单对比，不联网、不传文件）。
    /// <para>
    /// 房主把自己的实例扫成一份清单（相对路径 + 大小 + SHA256/SHA1），加入者拿这份清单与自己的实例比，
    /// 得到「缺哪些、哪些版本不一致、哪些是本地多出来的」。这一步就能解释大多数「为什么我进不去」，
    /// 而且完全离线，不会动到任何文件。
    /// </para>
    /// <para>
    /// 两种扫描范围。<c>content</c>（默认）只扫 mods / resourcepacks / shaderpacks，用于给已有实例补内容；
    /// <c>full</c> 连 config / 键位 / 脚本一起扫，用于「按房主的实例新建一个一模一样的实例」——
    /// 整合包常把键位与 mod 配置一起魔改，缺了这些进去就是各种不对劲。
    /// </para>
    /// <para>
    /// 两种范围都不碰 saves / logs / screenshots / PCL 运行数据：存档是个人数据，其余是启动器自己会重建的东西。
    /// SHA1 与 SHA256 都记，是因为后续阶段要拿 SHA1 去 Modrinth 反查版本、SHA256 做本地校验。
    /// </para>
    /// </summary>
    public static class ModLinkSync
    {

        /// <summary>清单版本号，格式变动时必须改，旧清单会被明确拒绝而不是被猜着用。</summary>
        public const int ManifestVersion = 1;

        /// <summary>清单范围：只内容型目录。</summary>
        public const string ScopeContent = "content";
        /// <summary>清单范围：完整实例（含配置、键位、脚本）。</summary>
        public const string ScopeFull = "full";

        /// <summary>只内容型范围参与的目录（相对实例根）。</summary>
        public static readonly string[] SyncFolders = { "mods", "resourcepacks", "shaderpacks" };

        /// <summary>
        /// 完整实例范围参与的目录。整合包的魔改通常落在 config / defaultconfigs / kubejs / scripts，
        /// 少一个都会让「新建出来的实例」和房主的不一样。
        /// </summary>
        public static readonly string[] FullGameFolders =
        {
            "mods", "config", "defaultconfigs", "kubejs", "scripts", "openloader",
            "patchouli_books", "resourcepacks", "shaderpacks"
        };

        /// <summary>完整实例范围额外纳入的根目录文件（键位与画面设置在 options.txt 里）。</summary>
        public static readonly string[] FullGameRootFiles = { "options.txt", "optionsof.txt" };

        /// <summary>哈希缓存的落点，与 Mod 资源的 SHA1 缓存分开，避免两种语义互相覆盖。</summary>
        private static string CacheFile => ModBase.PathTemp + @"Cache\LinkSyncHash.ini";

        #region 数据结构

        /// <summary>清单里的一个文件。</summary>
        public sealed class Entry
        {
            /// <summary>相对实例根的路径，统一用正斜杠。</summary>
            public string Path { get; set; }
            public long Size { get; set; }
            public string Sha256 { get; set; }
            public string Sha1 { get; set; }
            /// <summary>
            /// CurseForge 文件指纹（MurmurHash2，去四类空白）。
            /// <para>
            /// 必须由房主在扫描时算好：加入者手上没有这个文件，就无从计算指纹，
            /// 也就无法用 CurseForge 的 <c>/v1/fingerprints</c> 反查到官方下载地址。
            /// 只对 mods 目录下的文件计算，其他文件 CF 也不收录。
            /// </para>
            /// </summary>
            public uint? CfFingerprint { get; set; }
        }

        /// <summary>一份实例清单。</summary>
        public sealed class Manifest
        {
            public int Version { get; set; } = ManifestVersion;
            /// <summary>清单范围：<see cref="ScopeContent"/> 或 <see cref="ScopeFull"/>。</summary>
            public string Scope { get; set; } = ScopeContent;
            /// <summary>生成时间（ISO 8601），用于判断清单是否过期。</summary>
            public string Generated { get; set; }
            public string Instance { get; set; }
            /// <summary>自由文本，通常写「MC 版本 + 加载器」，供人判断两端环境是否一致。</summary>
            public string Description { get; set; }
            /// <summary>
            /// 房主的直连地址（AES-GCM 密文，密钥由邀请码的 network-secret 派生）。
            /// <para>
            /// 明文里不写内网 IP：清单会被转发、也可能被截图分享，内网拓扑不该裸奔。
            /// 受邀者手上本来就有邀请码，能解密；没有码的人拿到清单也只是一串密文。
            /// 注意这不是访问控制 —— 码被转发时对方照样能解密。
            /// </para>
            /// </summary>
            public string PublisherEndpoints { get; set; }
            public List<Entry> Files { get; set; } = new List<Entry>();
        }

        /// <summary>两份清单的差异。</summary>
        public sealed class Diff
        {
            /// <summary>房主有、本地没有。</summary>
            public List<Entry> Missing { get; } = new List<Entry>();
            /// <summary>两边都有、但内容不同（同路径不同哈希）。</summary>
            public List<Entry[]> Changed { get; } = new List<Entry[]>();
            /// <summary>本地有、房主没有（不删，只提示）。</summary>
            public List<Entry> Extra { get; } = new List<Entry>();
            /// <summary>两边完全一致。</summary>
            public List<Entry> Same { get; } = new List<Entry>();

            public bool IsClean => Missing.Count == 0 && Changed.Count == 0 && Extra.Count == 0;
        }

        #endregion

        #region 直连地址

        /// <summary>阶段 3 传输服务的默认端口（房主只读 HTTP 服务监听在这里）。</summary>
        public const int DefaultTransferPort = 25566;

        private const string EndpointKeyLabel = "pclnext-sync-endpoint|";

        /// <summary>
        /// 探测本机可被对方直连的地址，内网 IPv4 在前、公网 IPv6 在后。
        /// <para>
        /// 不探测公网 IPv4：国内家庭宽带大量是 CGNAT（100.64/10），没有端口映射根本不可达，
        /// 列出来只会让使用者白等。IPv6 是公网直连的，不需要任何映射，所以列在后面当第三档。
        /// </para>
        /// </summary>
        public static List<string> LocalEndpoints(int port = DefaultTransferPort)
        {
            List<string> lan = new List<string>();
            List<string> globalV6 = new List<string>();
            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;
                if (IsVirtualAdapter(nic))
                    continue;
                foreach (UnicastIPAddressInformation addr in nic.GetIPProperties().UnicastAddresses)
                {
                    IPAddress ip = addr.Address;
                    if (ip is null)
                        continue;
                    // 链路本地 fe80:: 跨不了子网，还会带作用域后缀，给别人也用不上
                    if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal)
                        continue;
                    if (ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.Loopback) ||
                        ip.Equals(IPAddress.IPv6Any) || ip.Equals(IPAddress.IPv6Loopback))
                        continue;
                    if (ip.AddressFamily == AddressFamily.InterNetwork && IsPrivateIPv4(ip))
                        lan.Add($"{ip}:{port}");
                    else if (ip.AddressFamily == AddressFamily.InterNetworkV6 && IsGlobalIPv6(ip))
                        globalV6.Add($"[{ip}]:{port}");
                }
            }
            lan.Sort(StringComparer.Ordinal);
            globalV6.Sort(StringComparer.Ordinal);
            List<string> result = new List<string>(lan);
            result.AddRange(globalV6);
            return result;
        }

        /// <summary>
        /// 排除 Docker / WSL / VMware / Hyper-V 这类虚拟网卡：它们的地址只在本机可达，
        /// 写进清单会让对方对着一个必然超时的地址干等。
        /// </summary>
        private static bool IsVirtualAdapter(NetworkInterface nic)
        {
            string text = (nic.Name + " " + nic.Description).ToLowerInvariant();
            foreach (string keyword in new[]
                     {
                         "vethernet", "hyper-v", "vmware", "virtualbox", "docker", "wsl",
                         "tap-", "tun-", "loopback", "npcap", "wireguard", "zerotier"
                     })
            {
                if (text.Contains(keyword))
                    return true;
            }
            return false;
        }

        private static bool IsPrivateIPv4(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            return b[0] == 10
                   || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                   || (b[0] == 192 && b[1] == 168);
        }

        private static bool IsGlobalIPv6(IPAddress ip)
        {
            byte[] b = ip.GetAddressBytes();
            // 只保留 2000::/3 全局单播
            return (b[0] & 0xE0) == 0x20;
        }

        private static byte[] DeriveEndpointKey(string secret)
        {
            // 用完整 network-secret（网名密钥 + 前缀）派生，而不是只用 8 位前缀：
            // 32 bit 的前缀可以被枚举，拿来当加密密钥等于没加密。
            return SHA256.HashData(Encoding.UTF8.GetBytes(EndpointKeyLabel + secret));
        }

        /// <summary>把直连地址加密后写入清单。空地址集合返回空串（清单里表示「没有可用直连地址」）。</summary>
        public static string SealEndpoints(string secret, IEnumerable<string> endpoints)
        {
            if (string.IsNullOrWhiteSpace(secret))
                throw new ArgumentException("缺少邀请码密钥，无法加密直连地址");
            string plain = string.Join("\n", (endpoints ?? Array.Empty<string>()).Where(e => !string.IsNullOrWhiteSpace(e)))
                .Trim();
            if (plain.Length == 0)
                return "";
            byte[] plainBytes = Encoding.UTF8.GetBytes(plain);
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] cipher = new byte[plainBytes.Length];
            byte[] tag = new byte[16];
            using (AesGcm aes = new AesGcm(DeriveEndpointKey(secret), 16))
                aes.Encrypt(nonce, plainBytes, cipher, tag);
            byte[] blob = new byte[12 + 16 + cipher.Length];
            Buffer.BlockCopy(nonce, 0, blob, 0, 12);
            Buffer.BlockCopy(tag, 0, blob, 12, 16);
            Buffer.BlockCopy(cipher, 0, blob, 28, cipher.Length);
            return Convert.ToBase64String(blob);
        }

        /// <summary>用邀请码密钥解开直连地址；密钥不对或密文被改过时抛 <see cref="ArgumentException"/>。</summary>
        public static List<string> OpenEndpoints(string secret, string blob)
        {
            if (string.IsNullOrWhiteSpace(blob))
                return new List<string>();
            if (string.IsNullOrWhiteSpace(secret))
                throw new ArgumentException("缺少邀请码，无法解密清单里的直连地址");
            byte[] blobBytes;
            try
            {
                blobBytes = Convert.FromBase64String(blob);
            }
            catch (FormatException ex)
            {
                throw new ArgumentException("直连地址不是合法的密文", ex);
            }
            if (blobBytes.Length < 28)
                throw new ArgumentException("直连地址密文长度不足");
            byte[] nonce = new byte[12];
            byte[] tag = new byte[16];
            byte[] cipher = new byte[blobBytes.Length - 28];
            Buffer.BlockCopy(blobBytes, 0, nonce, 0, 12);
            Buffer.BlockCopy(blobBytes, 12, tag, 0, 16);
            Buffer.BlockCopy(blobBytes, 28, cipher, 0, cipher.Length);
            byte[] plain = new byte[cipher.Length];
            try
            {
                using AesGcm aes = new AesGcm(DeriveEndpointKey(secret), 16);
                aes.Decrypt(nonce, cipher, tag, plain);
            }
            catch (CryptographicException ex)
            {
                throw new ArgumentException("邀请码与清单不匹配，解不出发送方的直连地址", ex);
            }
            return Encoding.UTF8.GetString(plain)
                .Split('\n')
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToList();
        }

        /// <summary>探测本机地址并加密写入清单。</summary>
        public static void AttachEndpoints(Manifest manifest, string secret, int port = DefaultTransferPort)
        {
            if (manifest is null)
                throw new ArgumentNullException(nameof(manifest));
            List<string> endpoints = LocalEndpoints(port);
            manifest.PublisherEndpoints = SealEndpoints(secret, endpoints);
            Logger.Info($"[LinkSync] 直连地址已加密写入清单：{endpoints.Count} 个（内网优先，IPv6 次之）");
        }

        #endregion

        #region 扫描

        /// <summary>扫描实例目录，生成清单。</summary>
        /// <param name="instanceDir">实例根目录（含 mods 等子目录的那一层）。</param>
        /// <param name="instanceName">显示用的实例名。</param>
        /// <param name="description">自由文本，建议写 MC 版本与加载器，便于人眼核对。</param>
        /// <param name="fullGame">
        /// 是否扫描完整实例（含 config、键位、脚本）。目标是「按房主的实例新建一个」，就该开；
        /// 只是给已有实例补 mod，关掉即可。
        /// </param>
        /// <param name="withFingerprint">
        /// 是否顺带算 CurseForge 指纹（只对 mods 下的文件）。房主侧开，加入者侧不需要：
        /// 指纹是为了让加入者能各自从 CurseForge 下到官方文件、只传增量。
        /// </param>
        public static Manifest Scan(string instanceDir, string instanceName, string description = "", bool fullGame = false,
            bool withFingerprint = false)
        {
            if (string.IsNullOrWhiteSpace(instanceDir) || !Directory.Exists(instanceDir))
                throw new DirectoryNotFoundException("实例目录不存在：" + instanceDir);
            Manifest manifest = new Manifest
            {
                Version = ManifestVersion,
                Scope = fullGame ? ScopeFull : ScopeContent,
                Generated = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:sszzz"),
                Instance = instanceName ?? "",
                Description = description ?? ""
            };
            string[] folders = fullGame ? FullGameFolders : SyncFolders;
            foreach (string folder in folders)
            {
                string dir = System.IO.Path.Combine(instanceDir, folder);
                if (!Directory.Exists(dir))
                    continue;
                IEnumerable<string> files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories);
                foreach (string file in files)
                    AddFile(manifest, instanceDir, file, withFingerprint);
            }
            if (fullGame)
            {
                foreach (string name in FullGameRootFiles)
                {
                    string file = System.IO.Path.Combine(instanceDir, name);
                    if (File.Exists(file))
                        AddFile(manifest, instanceDir, file, withFingerprint);
                }
            }
            manifest.Files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            Logger.Info($"[LinkSync] 扫描完成（{manifest.Scope}）：{instanceDir} → {manifest.Files.Count} 个文件");
            return manifest;
        }

        private static void AddFile(Manifest manifest, string instanceDir, string file, bool withFingerprint = false)
        {
            string name = System.IO.Path.GetFileName(file);
            // 跳过系统垃圾与临时文件：它们与「两端实例是否一致」无关
            if (name.StartsWith(".", StringComparison.Ordinal))
                return;
            if (name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                return;
            string relative = System.IO.Path.GetRelativePath(instanceDir, file).Replace('\\', '/');
            FileInfo info = new FileInfo(file);
            Entry entry = new Entry
            {
                Path = relative,
                Size = info.Length,
                Sha1 = GetHash(file, relative, info, true),
                Sha256 = GetHash(file, relative, info, false)
            };
            // CurseForge 只收录 mods 下的文件，别的目录算指纹没有意义
            if (withFingerprint && relative.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
                entry.CfFingerprint = GetFingerprint(file, relative, info);
            manifest.Files.Add(entry);
        }

        /// <summary>
        /// 算 CurseForge 指纹（MurmurHash2 / 去 0x09 / 0x0A / 0x0D / 0x20 四类空白），带磁盘缓存。
        /// <para>
        /// 算法与 <c>LocalResourceFile.CurseForgeHash</c> 同源，务必保持一致：差一个字节的空白处理，
        /// 指纹就和 CurseForge 官方对不上，反查会一律查不到。
        /// </para>
        /// </summary>
        private static uint GetFingerprint(string file, string relative, FileInfo info)
        {
            string cacheKey = $"{relative}-{info.Length}-{info.LastWriteTimeUtc.Ticks}-murmur2"
                .GetStableHashCode().ToString();
            string cached = ModBase.ReadIni(CacheFile, cacheKey);
            if (!string.IsNullOrEmpty(cached) && cached.RegexCheck(@"^\d+$"))
                return uint.Parse(cached);
            byte[] raw = File.ReadAllBytes(file);
            List<byte> data = new List<byte>(raw.Length);
            foreach (byte b in raw)
            {
                if (b == 9 || b == 10 || b == 13 || b == 32)
                    continue;
                data.Add(b);
            }
            uint hash = Murmur2(data);
            ModBase.WriteIni(CacheFile, cacheKey, hash.ToString());
            return hash;
        }

        /// <summary>MurmurHash2（种子 1），尾块按上游逐项赋值语义实现，不做标准 fall-through 累加。</summary>
        private static uint Murmur2(List<byte> data)
        {
            const uint M = 0x5BD1E995;
            int length = data.Count;
            uint h = (uint)(1 ^ length);
            int i = 0;
            int limit = length - 4;
            for (; i <= limit; i += 4)
            {
                uint k = data[i] | (uint)data[i + 1] << 8 | (uint)data[i + 2] << 16 | (uint)data[i + 3] << 24;
                k *= M;
                k ^= k >> 24;
                k *= M;
                h *= M;
                h ^= k;
            }
            switch (length - i)
            {
                case 3:
                    h ^= data[i] | (uint)data[i + 1] << 8;
                    h ^= (uint)data[i + 2] << 16;
                    h *= M;
                    break;
                case 2:
                    h ^= data[i] | (uint)data[i + 1] << 8;
                    h *= M;
                    break;
                case 1:
                    h ^= data[i];
                    h *= M;
                    break;
                default:
                    break;
            }
            h ^= h >> 13;
            h *= M;
            h ^= h >> 15;
            return h;
        }

        /// <summary>
        /// 取文件哈希，带磁盘缓存。键里带长度与修改时间，文件一改缓存自然失效，
        /// 不需要额外做失效判断（这与 Mod 资源走的是同一套思路）。
        /// </summary>
        private static string GetHash(string file, string relative, FileInfo info, bool sha1)
        {
            string cacheKey = $"{relative}-{info.Length}-{info.LastWriteTimeUtc.Ticks}-{(sha1 ? "1" : "256")}"
                .GetStableHashCode().ToString();
            string cached = ModBase.ReadIni(CacheFile, cacheKey);
            if (!string.IsNullOrEmpty(cached))
                return cached;
            string hash = CryptographyUtils.ComputeFileHash(
                file, sha1 ? CryptographyUtils.HashMethod.Sha1 : CryptographyUtils.HashMethod.Sha256);
            ModBase.WriteIni(CacheFile, cacheKey, hash);
            return hash;
        }

        #endregion

        #region 清单读写

        /// <summary>序列化为缩进 JSON，便于人直接看、也便于贴进聊天窗口。</summary>
        public static string ToJson(Manifest manifest)
        {
            if (manifest is null)
                throw new ArgumentNullException(nameof(manifest));
            return JsonConvert.SerializeObject(manifest, Formatting.Indented);
        }

        /// <summary>从 JSON 读回清单，格式不对时抛 <see cref="ArgumentException"/>，不做「尽力解析」。</summary>
        public static Manifest ParseJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new ArgumentException("清单内容为空");
            Manifest manifest;
            try
            {
                manifest = JsonConvert.DeserializeObject<Manifest>(json);
            }
            catch (Exception ex)
            {
                throw new ArgumentException("清单不是合法 JSON：" + ex.Message, ex);
            }
            if (manifest is null)
                throw new ArgumentException("清单内容为空");
            if (manifest.Version != ManifestVersion)
                throw new ArgumentException($"清单版本 {manifest.Version} 不受支持（当前只认 {ManifestVersion}）");
            if (string.IsNullOrWhiteSpace(manifest.Scope))
                manifest.Scope = ScopeContent;
            else if (!manifest.Scope.Equals(ScopeContent, StringComparison.OrdinalIgnoreCase) &&
                     !manifest.Scope.Equals(ScopeFull, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException($"清单范围 {manifest.Scope} 不受支持（只认 {ScopeContent} / {ScopeFull}）");
            else
                manifest.Scope = manifest.Scope.ToLowerInvariant();
            if (manifest.Files is null)
                manifest.Files = new List<Entry>();
            foreach (Entry entry in manifest.Files)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.Path))
                    throw new ArgumentException("清单里有空的路径");
                entry.Path = NormalizePath(entry.Path);
                // 阶段 3 会按这个路径去取文件，现在就把穿越拦掉，不留到传输阶段
                if (entry.Path.StartsWith("../", StringComparison.Ordinal) || entry.Path.Contains("/../"))
                    throw new ArgumentException("清单里的路径越界：" + entry.Path);
            }
            manifest.Files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            return manifest;
        }

        private static string NormalizePath(string path)
        {
            string result = path.Trim().Replace('\\', '/');
            while (result.StartsWith("/", StringComparison.Ordinal))
                result = result.Substring(1);
            return result;
        }

        public static void SaveManifest(Manifest manifest, string filePath)
        {
            FileUtils.Write(filePath, ToJson(manifest));
        }

        public static Manifest LoadManifest(string filePath)
        {
            return ParseJson(FileUtils.ReadAsString(filePath));
        }

        #endregion

        #region 对比

        /// <summary>
        /// 以房主清单为基准对比本地清单。房主是权威：本地多的不删，只报出来让人自己决定。
        /// </summary>
        public static Diff Compare(Manifest host, Manifest local)
        {
            if (host is null)
                throw new ArgumentNullException(nameof(host));
            if (local is null)
                throw new ArgumentNullException(nameof(local));
            Diff diff = new Diff();
            Dictionary<string, Entry> hostMap = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
            foreach (Entry entry in host.Files)
                hostMap[entry.Path] = entry;
            HashSet<string> localPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Entry entry in local.Files)
            {
                localPaths.Add(entry.Path);
                if (hostMap.TryGetValue(entry.Path, out Entry hostEntry))
                {
                    // 只比 SHA256：SHA1 是给平台反查用的，不参与一致性判断
                    if (string.Equals(hostEntry.Sha256, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                        diff.Same.Add(entry);
                    else
                        diff.Changed.Add(new[] { hostEntry, entry });
                }
                else
                {
                    diff.Extra.Add(entry);
                }
            }
            foreach (Entry entry in host.Files)
            {
                if (!localPaths.Contains(entry.Path))
                    diff.Missing.Add(entry);
            }
            return diff;
        }

        /// <summary>把差异整理成可以直接弹给人看的多行文本。</summary>
        /// <param name="diff">对比结果。</param>
        /// <param name="scope">清单范围，只影响开头那句说明，便于人确认自己比的是哪种口径。</param>
        /// <param name="detailLimit">每类最多列几条，避免弹窗被几十行撑爆。</param>
        public static string Describe(Diff diff, string scope = ScopeContent, int detailLimit = 8)
        {
            if (diff is null)
                throw new ArgumentNullException(nameof(diff));
            StringBuilder sb = new StringBuilder();
            sb.AppendLine(scope == ScopeFull
                ? "对比范围：完整实例（mods / config / 键位 / 脚本 / 资源包）"
                : "对比范围：只内容型目录（mods / 资源包 / 光影包），不含配置与键位");
            sb.AppendLine($"一致 {diff.Same.Count} 个；缺少 {diff.Missing.Count} 个；版本不一致 {diff.Changed.Count} 个；本地多余 {diff.Extra.Count} 个");
            if (diff.Missing.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("【缺少】本地没有这些文件，进服前需要补齐：");
                AppendEntries(sb, diff.Missing, detailLimit, e => e.Path);
            }
            if (diff.Changed.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("【版本不一致】同路径但内容不同，通常是版本装错：");
                AppendEntries(sb, diff.Changed, detailLimit,
                    pair => $"{pair[0].Path}（房主 {FormatSize(pair[0].Size)} / 本地 {FormatSize(pair[1].Size)}）");
            }
            if (diff.Extra.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("【本地多余】房主没有这些文件，可能导致崩溃或被服务端拒绝（不会自动删除）：");
                AppendEntries(sb, diff.Extra, detailLimit, e => e.Path);
            }
            return sb.ToString().TrimEnd();
        }

        private static void AppendEntries(StringBuilder sb, List<Entry> entries, int limit, Func<Entry, string> format)
        {
            for (int i = 0; i < entries.Count && i < limit; i++)
                sb.AppendLine("· " + format(entries[i]));
            if (entries.Count > limit)
                sb.AppendLine($"· …其余 {entries.Count - limit} 个");
        }

        private static void AppendEntries(StringBuilder sb, List<Entry[]> pairs, int limit, Func<Entry[], string> format)
        {
            for (int i = 0; i < pairs.Count && i < limit; i++)
                sb.AppendLine("· " + format(pairs[i]));
            if (pairs.Count > limit)
                sb.AppendLine($"· …其余 {pairs.Count - limit} 个");
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024)
                return bytes + " B";
            if (bytes < 1024 * 1024)
                return (bytes / 1024.0).ToString("0.0") + " KB";
            return (bytes / 1024.0 / 1024.0).ToString("0.0") + " MB";
        }

        #endregion

    }
}
