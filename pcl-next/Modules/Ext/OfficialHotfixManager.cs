using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MeloongCore;
using Newtonsoft.Json.Linq;
using PCL.Core.Hotfix;

namespace PCL
{
    internal enum OfficialHotfixState
    {
        Idle,
        Checking,
        UpToDate,
        Installed,
        Updated,
        Unsupported,
        NoApplicable,
        Failed
    }

    /// <summary>
    /// 官方补丁索引的一次只读快照，供扩展市场复用同一索引与路径解析规则。
    /// 读取快照不会改变补丁管理器的状态，也不会触发安装。
    /// </summary>
    internal sealed class OfficialHotfixIndexSnapshot
    {
        public HotfixIndex Index;
        public string Location = "";
        public string LocalBaseDir = "";
        public bool IsRemote;
        public bool Stale;
        /// <summary>本次索引来自程序内嵌兜底快照（远端索引/包不可达时使用）。</summary>
        public bool IsBuiltIn;

        /// <summary>把索引中的包地址解析为本地文件路径或 http(s) 绝对地址。</summary>
        public string ResolvePackageSource(string url, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(url))
            {
                error = "补丁包地址为空";
                return null;
            }
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                return url;

            if (!IsRemote)
            {
                string path = Path.GetFullPath(Path.Combine(LocalBaseDir ?? "", url.Replace('/', '\\')));
                return path;
            }

            if (!Uri.TryCreate(new Uri(Location), url, out var resolved) ||
                (resolved.Scheme != Uri.UriSchemeHttp && resolved.Scheme != Uri.UriSchemeHttps))
            {
                error = "无法解析补丁包地址：" + url;
                return null;
            }
            return resolved.ToString();
        }

        /// <summary>根据官方索引位置推导扩展清单地址；推导失败时返回空串（仅影响详情页展示）。</summary>
        public string ResolveManifestUrl(string extensionId)
        {
            try
            {
                if (IsRemote)
                    return new Uri(new Uri(Location), $"../{extensionId}/plugin.json").ToString();
                return Path.GetFullPath(Path.Combine(LocalBaseDir ?? "", "..", extensionId, "plugin.json"));
            }
            catch
            {
                return "";
            }
        }
    }

    /// <summary>
    /// 官方紧急补丁通道：读取官方索引，按当前 Next 的 VersionCode 自动选择补丁扩展版本，
    /// 需要时下载并校验后安装 / 覆盖更新。
    ///
    /// 关键约定：
    ///   - 索引可声明 minSupportedNextVersionCode：低于它即「补丁更新支持终止」，只停发补丁扩展，
    ///     不触碰启动器自身的更新链路；
    ///   - 已安装版本不低于索引目标时不降级、不重复下载；
    ///   - 更新保留用户原来的启用状态；用户禁用的补丁不会因此被重新启用；
    ///   - 所有失败只记录状态与日志，绝不阻塞启动或影响其它扩展。
    /// </summary>
    internal static class OfficialHotfixManager
    {
        /// <summary>默认官方索引地址（随 dev-Windows 分支的官方扩展目录发布）。</summary>
        public const string DefaultIndexUrl =
            "https://raw.githubusercontent.com/skchuowei/pcl_next/refs/heads/dev-Windows/extensions/official.hotfix/index.json";

        /// <summary>调试/自检用环境变量：http(s) 索引地址，或本地索引文件路径。</summary>
        public const string IndexOverrideEnv = "PCL_HOTFIX_INDEX";

        private static readonly TimeSpan IndexTtl = TimeSpan.FromMinutes(30);
        private static readonly object SyncRoot = new object();
        private static int _started;
        private static OfficialHotfixState _state = OfficialHotfixState.Idle;
        private static string _message = "尚未检查官方补丁";
        private static string _statusText = "官方补丁：尚未检查";

        public static OfficialHotfixState State
        {
            get { lock (SyncRoot) return _state; }
        }

        public static string Message
        {
            get { lock (SyncRoot) return _message; }
        }

        /// <summary>供扩展页直接展示的一行状态文字。</summary>
        public static string StatusText
        {
            get { lock (SyncRoot) return _statusText; }
        }

        public static string IndexLocation
        {
            get
            {
                string env = Environment.GetEnvironmentVariable(IndexOverrideEnv);
                return string.IsNullOrWhiteSpace(env) ? DefaultIndexUrl : env.Trim();
            }
        }

        /// <summary>
        /// 只读加载官方补丁索引快照（远处走 GitHub 缓存层，本地路径直接读文件）。
        /// 与 <see cref="CheckAndApply"/> 共用同一索引地址、TTL 和解析校验，但不改状态、不安装。
        /// </summary>
        public static bool TryLoadIndexSnapshot(out OfficialHotfixIndexSnapshot snapshot, out string error)
        {
            snapshot = null;
            error = "";
            string env = Environment.GetEnvironmentVariable(IndexOverrideEnv);
            bool usingDefault = string.IsNullOrWhiteSpace(env);
            string location = IndexLocation.Trim();
            try
            {
                bool isRemote = Uri.TryCreate(location, UriKind.Absolute, out var indexUri) &&
                                (indexUri.Scheme == Uri.UriSchemeHttp || indexUri.Scheme == Uri.UriSchemeHttps);
                if (isRemote)
                {
                    string indexText;
                    bool stale = false;
                    try
                    {
                        indexText = ModGitHub.GetTextCached(location, ModGitHub.AcceptRaw, IndexTtl, out stale);
                    }
                    catch (Exception ex) when (usingDefault && ex is not GitHubRateLimitException)
                    {
                        if (TryLoadBuiltInSnapshot(out snapshot, out error))
                            return true;
                        throw;
                    }

                    if (indexText is null)
                    {
                        if (usingDefault && TryLoadBuiltInSnapshot(out snapshot, out error))
                            return true;
                        error = "官方补丁索引不存在（404）";
                        return false;
                    }
                    return TryCreateSnapshot(indexText, location, null, true, stale, false, out snapshot, out error);
                }

                string localPath = Path.GetFullPath(location);
                if (!File.Exists(localPath))
                {
                    error = "官方补丁索引文件不存在：" + localPath;
                    return false;
                }
                string text = File.ReadAllText(localPath, Encoding.UTF8);
                return TryCreateSnapshot(text, localPath, Path.GetDirectoryName(localPath) ?? "", false, false, false,
                    out snapshot, out error);
            }
            catch (Exception ex)
            {
                error = "官方补丁索引读取失败：" + ex.Message;
                return false;
            }
        }

        private static bool TryCreateSnapshot(string indexText, string location, string baseDir, bool isRemote,
            bool stale, bool builtIn, out OfficialHotfixIndexSnapshot snapshot, out string error)
        {
            snapshot = null;
            error = "";
            var index = HotfixIndex.Parse(indexText, out string parseError);
            if (index is null)
            {
                error = "官方补丁索引解析失败：" + parseError;
                return false;
            }
            snapshot = new OfficialHotfixIndexSnapshot
            {
                Index = index,
                Location = isRemote ? location : Path.GetFullPath(location),
                LocalBaseDir = baseDir ?? "",
                IsRemote = isRemote,
                Stale = stale,
                IsBuiltIn = builtIn
            };
            return true;
        }

        /// <summary>远端默认索引不可达时的兜底快照：索引来自程序内嵌的构建时快照，Location 仍按默认远端地址解析。</summary>
        private static bool TryLoadBuiltInSnapshot(out OfficialHotfixIndexSnapshot snapshot, out string error)
        {
            snapshot = null;
            error = "";
            if (!TryLoadBuiltInIndex(out string json))
            {
                error = "未内置官方补丁索引";
                return false;
            }
            if (!TryCreateSnapshot(json, DefaultIndexUrl, null, true, false, true, out snapshot, out error))
                return false;
            Logger.Warn("[Hotfix] 远端官方补丁索引不可用，扩展市场/补丁通道使用内置兜底索引");
            return true;
        }

        private const string BuiltInResourcePrefix = "official.hotfix.";

        private static bool TryLoadBuiltInIndex(out string json)
        {
            json = null;
            if (!TryReadBuiltInResource("official.hotfix.index.json", out byte[] bytes))
                return false;
            json = Encoding.UTF8.GetString(bytes);
            return true;
        }

        private static bool TryReadBuiltInResource(string resourceName, out byte[] bytes)
        {
            bytes = null;
            try
            {
                using var stream = typeof(OfficialHotfixManager).Assembly.GetManifestResourceStream(resourceName);
                if (stream is null) return false;
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                bytes = memory.ToArray();
                return bytes.Length > 0;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[Hotfix] 读取内置资源失败：" + resourceName);
                return false;
            }
        }

        /// <summary>尝试读取内嵌的官方补丁包（优先按索引相对路径匹配，也支持默认 raw 绝对地址反推相对路径）。</summary>
        private static bool TryReadBuiltInPackage(string url, out byte[] bytes)
        {
            bytes = null;
            if (string.IsNullOrWhiteSpace(url)) return false;
            string relative = url.Trim();
            if (Uri.TryCreate(relative, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                const string marker = "/extensions/official.hotfix/";
                int markerIndex = uri.AbsolutePath.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (markerIndex < 0) return false;
                relative = uri.AbsolutePath.Substring(markerIndex + marker.Length);
            }
            relative = relative.Replace('\\', '/').TrimStart('/');
            if (relative.Length == 0 || relative.Contains("..", StringComparison.Ordinal)) return false;
            string resourceName = BuiltInResourcePrefix + relative.Replace('/', '.');
            return TryReadBuiltInResource(resourceName, out bytes);
        }

        private static void SetState(OfficialHotfixState state, string message, string statusText)
        {
            lock (SyncRoot)
            {
                _state = state;
                _message = message ?? "";
                _statusText = "官方补丁：" + (string.IsNullOrEmpty(statusText) ? _message : statusText);
            }
        }

        /// <summary>启动期在后台线程检查一次，幂等。</summary>
        public static void StartBackground()
        {
            if (Interlocked.Exchange(ref _started, 1) != 0)
                return;
            Task.Run(() =>
            {
                try
                {
                    CheckAndApply();
                }
                catch (Exception ex)
                {
                    // 启动期的网络超时 / 取消是常见情况（国内直连 GitHub raw 基本必超时），
                    // 不该把三段 inner exception 堆栈刷进日志、也不该吓用户：
                    // 这里只留一条可读结论，真正的逻辑异常（索引格式、安装失败）仍打完整堆栈。
                    if (IsTransientNetworkFailure(ex))
                    {
                        Logger.Info("[Hotfix] 官方补丁检查未完成（网络超时或不可达）：" + ex.Message);
                        SetState(OfficialHotfixState.Failed, "网络超时", "检查失败（网络超时）");
                    }
                    else
                    {
                        Logger.Warn(ex, "[Hotfix] 官方补丁后台检查失败");
                        SetState(OfficialHotfixState.Failed, ex.Message, "检查失败（" + ex.Message + "）");
                    }
                }
            });
        }

        /// <summary>
        /// 是否为「网络原因」导致的失败：超时、取消、连接被重置、DNS 失败。
        /// 这类异常在启动期不值得打完整堆栈；索引格式错误、安装失败等逻辑问题仍需全量记录。
        /// </summary>
        private static bool IsTransientNetworkFailure(Exception ex)
        {
            for (Exception cur = ex; cur is not null; cur = cur.InnerException)
            {
                if (cur is TaskCanceledException or OperationCanceledException or TimeoutException ||
                    cur is System.Net.Sockets.SocketException ||
                    cur is System.Net.Http.HttpRequestException ||
                    cur is IOException)
                    return true;
            }
            return false;
        }

        /// <summary>执行一次完整检查（同步）。返回是否成功读取并处理了索引。</summary>
        public static bool CheckAndApply()
        {
            var lines = new List<string>();
            bool ok = RunOnce(null, lines);
            foreach (string line in lines)
                Logger.Info("[Hotfix] " + line);
            return ok;
        }

        /// <summary>
        /// 扩展市场「官方补丁扩展」条目的安装入口：由 Next 按当前 VersionCode 重新读取官方索引，
        /// 自动选择并安装 / 更新所有适用的修复包；返回本次处理的扩展 id 列表。
        /// 当前版本被 EOL 或没有适用通道时抛出用户可读异常。
        /// </summary>
        public static List<string> InstallForCurrentNext(Action<string> onStage = null)
        {
            // 后台启动检查可能仍在进行；等它结束再接管，避免重复下载
            for (int i = 0; i < 600 && State == OfficialHotfixState.Checking; i++)
                Thread.Sleep(100);

            if (!TryLoadIndexSnapshot(out var snapshot, out string loadError))
                throw new Exception(loadError);

            var selection = snapshot.Index.Select(ModBase.VersionCode);
            if (selection.Kind == HotfixSelectionKind.Unsupported)
                throw new Exception(string.IsNullOrWhiteSpace(selection.Message)
                    ? HotfixIndex.DefaultSupportEndedMessage
                    : selection.Message);
            if (selection.Kind == HotfixSelectionKind.NoApplicableChannel || selection.Selected.Count == 0)
                throw new Exception(string.IsNullOrWhiteSpace(selection.Message)
                    ? "当前启动器版本没有适用的官方补丁通道"
                    : selection.Message);

            onStage?.Invoke("正在由 Next 自动选择适用版本…");

            bool ok = false;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                ok = CheckAndApply();
                if (ok) break;
                Thread.Sleep(200);
            }
            if (!ok || State == OfficialHotfixState.Failed)
                throw new Exception(string.IsNullOrWhiteSpace(Message) ? "官方补丁安装失败" : Message);
            if (State == OfficialHotfixState.Unsupported || State == OfficialHotfixState.NoApplicable)
                throw new Exception(string.IsNullOrWhiteSpace(Message) ? "当前版本没有适用的官方补丁" : Message);

            return selection.Selected.Select(item => item.Patch.ExtensionId).ToList();
        }

        private static bool RunOnce(string indexOverride, List<string> lines)
        {
            lock (SyncRoot)
            {
                // 防止并发重复检查；状态为 Checking 期间直接返回
                if (_state == OfficialHotfixState.Checking)
                    return false;
                _state = OfficialHotfixState.Checking;
                _message = "正在检查官方补丁…";
                _statusText = "官方补丁：正在检查…";
            }

            string tempPackage = null;
            try
            {
                string location = indexOverride;
                if (string.IsNullOrWhiteSpace(location))
                    location = IndexLocation;
                location = location.Trim();

                bool isRemote = Uri.TryCreate(location, UriKind.Absolute, out var indexUri) &&
                                (indexUri.Scheme == Uri.UriSchemeHttp || indexUri.Scheme == Uri.UriSchemeHttps);
                bool usingDefault = string.IsNullOrWhiteSpace(indexOverride) &&
                                    string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(IndexOverrideEnv));
                string baseDir = null;
                string indexText = null;
                bool builtIn = false;
                if (isRemote)
                {
                    bool stale = false;
                    try
                    {
                        indexText = ModGitHub.GetTextCached(location, ModGitHub.AcceptRaw, IndexTtl, out stale);
                    }
                    catch (Exception ex) when (usingDefault)
                    {
                        if (TryLoadBuiltInIndex(out string fallbackText))
                        {
                            indexText = fallbackText;
                            builtIn = true;
                            location = DefaultIndexUrl;
                            Logger.Warn("[Hotfix] 远端官方补丁索引不可用，使用内置兜底索引：" + ex.Message);
                        }
                        else
                        {
                            throw;
                        }
                    }

                    if (indexText is null)
                    {
                        if (usingDefault && TryLoadBuiltInIndex(out string fallbackText))
                        {
                            indexText = fallbackText;
                            builtIn = true;
                            location = DefaultIndexUrl;
                            lines.Add($"索引不存在（404）：{location}，使用内置兜底索引");
                        }
                        else
                        {
                            SetState(OfficialHotfixState.Failed, "官方补丁索引不存在（404）", "检查失败（索引 404）");
                            lines.Add($"索引不存在（404）：{location}");
                            return false;
                        }
                    }
                    else if (!builtIn)
                    {
                        lines.Add($"索引来源：{location}（远程{(stale ? "，来自过期缓存" : "")}）");
                    }
                    else
                    {
                        lines.Add("索引来源：程序内置兜底索引（远端不可达）");
                    }
                }
                else
                {
                    string localPath = Path.GetFullPath(location);
                    if (!File.Exists(localPath))
                    {
                        SetState(OfficialHotfixState.Failed, "官方补丁索引文件不存在：" + localPath, "检查失败（索引文件不存在）");
                        lines.Add("索引文件不存在：" + localPath);
                        return false;
                    }
                    indexText = File.ReadAllText(localPath, Encoding.UTF8);
                    baseDir = Path.GetDirectoryName(localPath) ?? "";
                    lines.Add($"索引来源：{localPath}（本地）");
                }

                var index = HotfixIndex.Parse(indexText, out string parseError);
                if (index is null)
                {
                    SetState(OfficialHotfixState.Failed, "索引解析失败：" + parseError, "检查失败（索引格式错误）");
                    lines.Add("索引解析失败：" + parseError);
                    return false;
                }

                var selection = index.Select(ModBase.VersionCode);
                lines.Add($"当前 Next：{ModBase.VersionBaseName}（VersionCode {ModBase.VersionCode}），" +
                          $"选择结果：{selection.Kind}" + (selection.Message.Length > 0 ? "，" + selection.Message : ""));

                if (selection.Kind == HotfixSelectionKind.Unsupported)
                {
                    SetState(OfficialHotfixState.Unsupported, selection.Message, selection.Message);
                    lines.Add("补丁更新支持已终止：不下载、不更新补丁扩展；启动器本身仍可正常更新。");
                    if (index.MinSupportedNextVersionCode > 0)
                        lines.Add($"索引声明的最低支持 VersionCode：{index.MinSupportedNextVersionCode}");
                    return true;
                }

                if (selection.Kind == HotfixSelectionKind.NoApplicableChannel ||
                    selection.Selected.Count == 0)
                {
                    SetState(OfficialHotfixState.NoApplicable, selection.Message, "当前版本没有适用的补丁");
                    lines.Add("当前版本没有适用的补丁通道。");
                    return true;
                }

                var installedNow = new List<string>();
                var unchanged = new List<string>();
                bool anyUpdated = false;
                foreach (var selected in selection.Selected)
                {
                    var patch = selected.Patch;
                    var channel = selected.Channel;
                    string label = $"{patch.Id} {channel.ExtensionVersion}";

                    var existing = ExtStore.Records.FirstOrDefault(r =>
                        string.Equals(r.Id, patch.ExtensionId, StringComparison.OrdinalIgnoreCase));
                    if (existing is not null && existing.Manifest is not null && string.IsNullOrEmpty(existing.Error))
                    {
                        int cmp = HotfixIndex.CompareVersions(existing.Manifest.Version, channel.ExtensionVersion);
                        if (cmp >= 0)
                        {
                            unchanged.Add(label);
                            lines.Add($"{patch.Id}：已安装 {existing.Manifest.Version}，不低于索引目标 {channel.ExtensionVersion}，跳过");
                            continue;
                        }
                        lines.Add($"{patch.Id}：已安装 {existing.Manifest.Version}，准备更新到 {channel.ExtensionVersion}");
                    }
                    else
                    {
                        lines.Add($"{patch.Id}：未安装，准备安装 {channel.ExtensionVersion}");
                    }

                    byte[] packageBytes = null;
                    if (builtIn && TryReadBuiltInPackage(channel.Url, out byte[] builtInBytes))
                    {
                        packageBytes = builtInBytes;
                        lines.Add($"{patch.Id}：使用内置兜底扩展包 {channel.Url}（{builtInBytes.Length} 字节）");
                    }

                    if (packageBytes is null)
                    {
                        string packagePath = ResolvePackageSource(channel.Url, baseDir, isRemote, location, out string resolveError);
                        if (packagePath is null)
                        {
                            SetState(OfficialHotfixState.Failed, resolveError, "检查失败（" + resolveError + "）");
                            lines.Add(resolveError);
                            return false;
                        }

                        if (File.Exists(packagePath))
                        {
                            packageBytes = File.ReadAllBytes(packagePath);
                        }
                        else
                        {
                            // http(s) 地址：走 GitHub 候选/镜像层
                            packageBytes = ModGitHub.GetBytes(packagePath);
                        }
                    }

                    if (channel.Size > 0 && packageBytes.LongLength != channel.Size)
                    {
                        string err = $"扩展包大小不符（期望 {channel.Size}，实际 {packageBytes.LongLength}）";
                        SetState(OfficialHotfixState.Failed, err, "检查失败（扩展包校验失败）");
                        lines.Add($"{patch.Id}：{err}，已拒绝安装");
                        return false;
                    }
                    string actualSha = Convert.ToHexString(SHA256.HashData(packageBytes)).ToLowerInvariant();
                    if (!string.Equals(actualSha, channel.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        string err = "扩展包 sha256 校验失败";
                        SetState(OfficialHotfixState.Failed, err, "检查失败（扩展包校验失败）");
                        lines.Add($"{patch.Id}：{err}（期望 {channel.Sha256}，实际 {actualSha}），已拒绝安装");
                        return false;
                    }

                    string cacheDir = ExtStore.RootDir + @".cache\hotfix\";
                    DirectoryUtils.Create(cacheDir);
                    tempPackage = cacheDir + patch.ExtensionId + "-" + channel.ExtensionVersion + "-" +
                                  Guid.NewGuid().ToString("N").Substring(0, 6) + ".pclnx";
                    File.WriteAllBytes(tempPackage, packageBytes);

                    bool existedBefore = existing is not null &&
                                         DirectoryUtils.Exists(PathUtils.RemoveSlashSuffix(existing.Dir));
                    string installedId = ExtStore.InstallOrUpdate(
                        tempPackage,
                        expectedId: patch.ExtensionId,
                        sourceLabel: "official-hotfix",
                        expectedVersion: channel.ExtensionVersion);
                    lines.Add($"{patch.Id}：{(existedBefore ? "已更新" : "已安装")}扩展 {installedId} {channel.ExtensionVersion}" +
                              $"（sha256 {actualSha.Substring(0, 12)}…，{packageBytes.Length} 字节）");
                    installedNow.Add(label);
                    anyUpdated |= existedBefore;
                }

                if (installedNow.Count > 0)
                {
                    string joined = string.Join("、", installedNow);
                    SetState(anyUpdated ? OfficialHotfixState.Updated : OfficialHotfixState.Installed,
                        "已就绪：" + joined, (anyUpdated ? "已更新 " : "已安装 ") + joined);
                }
                else
                {
                    string joined = string.Join("、", unchanged);
                    SetState(OfficialHotfixState.UpToDate,
                        joined.Length > 0 ? "已是最新：" + joined : "没有需要处理的补丁",
                        joined.Length > 0 ? "已是最新（" + joined + "）" : "没有需要处理的补丁");
                }
                return true;
            }
            catch (GitHubRateLimitException ex)
            {
                SetState(OfficialHotfixState.Failed, ex.Message, "检查失败（GitHub 限流）");
                lines.Add("GitHub 限流：" + ex.Message);
                return false;
            }
            catch (Exception ex)
            {
                SetState(OfficialHotfixState.Failed, ex.Message, "检查失败（" + ex.Message + "）");
                lines.Add("检查失败：" + ex);
                return false;
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempPackage))
                {
                    try
                    {
                        if (File.Exists(tempPackage))
                            File.Delete(tempPackage);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "[Hotfix] 清理临时扩展包失败：" + tempPackage);
                    }
                }
            }
        }

        /// <summary>把索引中的包地址解析为本地文件路径或 http(s) 绝对地址。</summary>
        private static string ResolvePackageSource(string url, string localBaseDir, bool indexIsRemote,
            string indexLocation, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(url))
            {
                error = "补丁包地址为空";
                return null;
            }
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                return url;

            if (!indexIsRemote)
            {
                string path = Path.GetFullPath(Path.Combine(localBaseDir ?? "", url.Replace('/', '\\')));
                return path;
            }

            var baseUri = new Uri(indexLocation);
            if (!Uri.TryCreate(baseUri, url, out var resolved) ||
                (resolved.Scheme != Uri.UriSchemeHttp && resolved.Scheme != Uri.UriSchemeHttps))
            {
                error = "无法解析补丁包地址：" + url;
                return null;
            }
            return resolved.ToString();
        }

        /// <summary>
        /// --hotfix-test 自检入口：对本地索引执行一次真实检查，并验证补丁库替换能落到临时 MC 目录。
        /// 报告写到 &lt;启动器目录&gt;\PCL\hotfix-test.txt。
        /// </summary>
        public static void RunSelfTest(string indexPath)
        {
            var lines = new List<string>();
            lines.Add("官方补丁通道自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            lines.Add("当前 Next：" + ModBase.VersionBaseName + "（VersionCode " + ModBase.VersionCode + "）");
            lines.Add("索引：" + indexPath);
            lines.Add("");

            bool ok = RunOnce(indexPath, lines);
            lines.Add("");
            lines.Add($"[安装结果] ok={ok} state={State} message={Message}");

            string tempMc = null;
            try
            {
                var hotfix = ExtRuntime.Hotfixes.FirstOrDefault();
                if (hotfix is null)
                {
                    lines.Add("[库替换] 当前没有生效的 hotfix（EOL/未安装/清单不兼容时属预期）");
                }
                else
                {
                    tempMc = PathUtils.AddSlashSuffix(Path.Combine(Path.GetTempPath(),
                        "pcl-hotfix-selftest-" + Guid.NewGuid().ToString("N").Substring(0, 8)));
                    DirectoryUtils.Create(tempMc);

                    // 构造 1.21.4 形态的最小版本 Json：3.3.3 主库 + natives-windows
                    var json = JObject.Parse(@"{
                      ""libraries"": [
                        { ""name"": ""org.lwjgl:lwjgl-freetype:3.3.3"",
                          ""downloads"": { ""artifact"": {
                            ""path"": ""org/lwjgl/lwjgl-freetype/3.3.3/lwjgl-freetype-3.3.3.jar"",
                            ""sha1"": ""a0db6c84a8becc8ca05f9dbfa985edc348a824c7"",
                            ""size"": 450896,
                            ""url"": ""https://libraries.minecraft.net/org/lwjgl/lwjgl-freetype/3.3.3/lwjgl-freetype-3.3.3.jar"" } } },
                        { ""name"": ""org.lwjgl:lwjgl-freetype:3.3.3:natives-windows"",
                          ""downloads"": { ""artifact"": {
                            ""path"": ""org/lwjgl/lwjgl-freetype/3.3.3/lwjgl-freetype-3.3.3-natives-windows.jar"",
                            ""sha1"": ""81091b006dbb43fab04c8c638e9ac87c51b4096d"",
                            ""size"": 1035586,
                            ""url"": ""https://libraries.minecraft.net/org/lwjgl/lwjgl-freetype/3.3.3/lwjgl-freetype-3.3.3-natives-windows.jar"" } } }
                      ]
                    }");

                    var entries = ModMinecraft.McLibListGetWithJson(json, false, tempMc);
                    lines.Add("[库替换] 生成支持库列表：" + entries.Count + " 项");
                    foreach (var entry in entries)
                    {
                        string exists = File.Exists(entry.LocalPath) ? "存在" : "缺失";
                        lines.Add($"  - {entry.OriginalName} => {entry.LocalPath}（{entry.Size}，{exists}）");
                    }

                    var main = entries.FirstOrDefault(e =>
                        string.Equals(e.OriginalName, "org.lwjgl:lwjgl-freetype:3.3.3", StringComparison.OrdinalIgnoreCase));
                    var natives = entries.FirstOrDefault(e =>
                        string.Equals(e.OriginalName, "org.lwjgl:lwjgl-freetype:3.3.3-pclnext-2.15.0:natives-windows",
                            StringComparison.OrdinalIgnoreCase));
                    lines.Add("[库替换] 主库保持 3.3.3：" + (main is not null));
                    lines.Add("[库替换] Natives 已替换为补丁坐标：" + (natives is not null));
                    if (natives is not null)
                    {
                        bool fileOk = File.Exists(natives.LocalPath);
                        lines.Add($"  补丁文件已落地：{fileOk}；SHA1 与声明一致：{natives.SHA1}" +
                                  (fileOk ? $"（实际 {ComputeSha1(natives.LocalPath)}）" : ""));
                    }
                }
            }
            catch (Exception ex)
            {
                lines.Add("[库替换] 验证异常：" + ex);
            }
            finally
            {
                if (!string.IsNullOrEmpty(tempMc))
                {
                    try
                    {
                        if (Directory.Exists(tempMc))
                            Directory.Delete(tempMc, true);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "[Hotfix] 清理自检临时 MC 目录失败：" + tempMc);
                    }
                }
            }

            try
            {
                DirectoryUtils.Create(Paths.Base + @"PCL\");
                string reportPath = Paths.Base + @"PCL\hotfix-test.txt";
                File.WriteAllText(reportPath, string.Join("\r\n", lines), new UTF8Encoding(false));
                Logger.Info("[Hotfix] 自检报告写入 " + reportPath);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[Hotfix] 自检报告写入失败");
            }
            foreach (string line in lines)
                Logger.Info("[HotfixSelfTest] " + line);
        }

        private static string ComputeSha1(string path)
        {
            try
            {
                using var stream = File.OpenRead(path);
                return Convert.ToHexString(SHA1.HashData(stream)).ToLowerInvariant();
            }
            catch
            {
                return "";
            }
        }
    }
}