using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MeloongCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace PCL
{
    /// <summary>一条已安装扩展的运行时记录。Dir 带尾斜杠。</summary>
    internal class ExtRecord
    {
        public string Id = "";
        public string Dir = "";
        public ExtManifest Manifest;
        /// <summary>用户是否启用（索引里的开关）。</summary>
        public bool Enabled = true;
        /// <summary>清单解析 / 包校验失败的原因；空串表示正常。</summary>
        public string Error = "";
        public string InstallAt = "";
        public string Source = "local";

        public string DisplayName => Manifest is null ? Id : Manifest.Name;
        public string DisplayVersion => Manifest is null ? "" : Manifest.Version;
        /// <summary>只有「无错误 + 已启用」的扩展才向运行期提供数据。</summary>
        public bool IsActive => Enabled && Manifest is not null && Error.Length == 0;
    }

    /// <summary>索引文件 extensions.json 中的一项。</summary>
    internal class ExtIndexItem
    {
        public bool Enabled = true;
        public string InstallAt = "";
        public string Source = "local";
    }

    /// <summary>
    /// 扩展包管理：目录约定、安装、启用/禁用、卸载、索引持久化。
    ///
    /// 目录约定（与 docs/扩展规范.md 一致）：
    ///   &lt;启动器目录&gt;PCL\Extensions\&lt;id&gt;\plugin.json
    ///   &lt;启动器目录&gt;PCL\Extensions\extensions.json     ← 启用状态索引（宿主维护）
    ///
    /// 本类只做「数据包」层面的事，绝不 Assembly.Load / Process.Start 包内代码；
    /// 外部工具只在扩展页内经用户二次确认后由 UI 触发（见 PageSetupExt）。
    /// </summary>
    internal static class ExtStore
    {
        public static string RootDir => Paths.Base + @"PCL\Extensions\";
        public static string StagingDir => RootDir + @".staging\";
        public static string IndexPath => RootDir + "extensions.json";
        public const string ManifestFileName = "plugin.json";
        /// <summary>
        /// 扩展包的对外独立后缀。容器本体是 zip，用专属后缀是为了让扩展包可被一眼认出、
        /// 也便于以后做文件关联；解压不依赖后缀（ExtractToDirectory 只对 .gz 特判），
        /// 因此 .pclnx 与 .zip 走同一条带 ZipSlip 防护的解压路径。
        /// </summary>
        public const string PackageExtension = "pclnx";
        /// <summary>
        /// 待删除目录前缀。L1 扩展卸载时 dll 可能仍被加载上下文占着句柄，
        /// 删不掉就先整体挪进 .staging\trash-…，下次启动（文件句柄已释放）再清。
        /// </summary>
        private const string TrashPrefix = "trash-";
        /// <summary>包内禁止出现的本地库扩展名（计划 §5.4）。</summary>
        private static readonly string[] ForbiddenExtensions = { "so", "dylib", "node" };

        public static readonly List<ExtRecord> Records = new List<ExtRecord>();
        private static readonly Dictionary<string, ExtIndexItem> Index = new Dictionary<string, ExtIndexItem>();
        private static readonly object SyncRoot = new object();
        private static bool _initialized;

        /// <summary>启动期初始化：建目录、读索引、扫描包。不加载任何代码。</summary>
        public static void Initialize()
        {
            lock (SyncRoot)
            {
                try
                {
                    DirectoryUtils.Create(RootDir);
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, $"创建扩展目录失败：{RootDir}");
                }
                _initialized = true;
                CleanupTrash();
                Reload();
            }
        }

        /// <summary>
        /// 清理上次运行留下的待删除目录（.staging\trash-*）。
        /// 这些目录里的 dll 在上一进程卸载扩展时还被加载上下文占着，重启后句柄已释放，可以真删了。
        /// </summary>
        private static void CleanupTrash()
        {
            try
            {
                if (!DirectoryUtils.Exists(StagingDir))
                    return;
                foreach (string dir in DirectoryUtils.EnumerateDirectories(StagingDir))
                {
                    string name = PathUtils.GetLastPart(dir);
                    if (string.IsNullOrEmpty(name) ||
                        !name.StartsWith(TrashPrefix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    try
                    {
                        DirectoryUtils.Delete(dir, toRecycleBin: false);
                        Logger.Info($"已清理待删除扩展目录：{name}");
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, $"清理待删除扩展目录失败：{dir}");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "清理待删除扩展目录时出错");
            }
        }

        /// <summary>重新扫描扩展目录并按索引恢复启用状态。安装 / 卸载后也要调用。</summary>
        public static void Reload()
        {
            lock (SyncRoot)
            {
                Records.Clear();
                Index.Clear();
                LoadIndex();
                if (!DirectoryUtils.Exists(RootDir))
                {
                    ExtRuntime.Rebuild(Records);
                    return;
                }

                foreach (string dir in DirectoryUtils.EnumerateDirectories(RootDir))
                {
                    string folderName = PathUtils.GetLastPart(dir);
                    // .staging 等内部目录、隐藏目录一律跳过
                    if (string.IsNullOrEmpty(folderName) || folderName.StartsWith("."))
                        continue;

                    var record = new ExtRecord
                    {
                        Id = folderName,
                        Dir = PathUtils.AddSlashSuffix(dir),
                        InstallAt = SafeCreationTime(dir),
                        Source = Index.TryGetValue(folderName, out var item0) ? item0.Source : "local",
                        Enabled = Index.TryGetValue(folderName, out var item1) ? item1.Enabled : true
                    };

                    string manifestPath = record.Dir + ManifestFileName;
                    if (!FileUtils.Exists(manifestPath))
                    {
                        record.Error = "缺少 " + ManifestFileName;
                    }
                    else
                    {
                        try
                        {
                            var manifest = ExtManifest.Parse(FileUtils.ReadAsString(manifestPath), out string error);
                            if (manifest is null)
                            {
                                record.Error = error;
                            }
                            else if (!string.Equals(manifest.Id, folderName, StringComparison.OrdinalIgnoreCase))
                            {
                                record.Error = $"清单 id（{manifest.Id}）与目录名（{folderName}）不一致";
                            }
                            else
                            {
                                record.Manifest = manifest;
                                record.Id = manifest.Id;
                                record.InstallAt = Index.TryGetValue(manifest.Id, out var item2) && !string.IsNullOrEmpty(item2.InstallAt)
                                    ? item2.InstallAt
                                    : record.InstallAt;
                            }
                        }
                        catch (Exception ex)
                        {
                            record.Error = "读取清单失败：" + ex.Message;
                        }
                    }

                    Records.Add(record);
                }

                Records.Sort((a, b) => string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase));
                ExtRuntime.Rebuild(Records);
                // 代码级（L1）扩展交给宿主加载；关闭开关时这里会把已加载的卸掉
                MixinHost.Sync(Records);
            }
            Logger.Info($"扩展扫描完成：{Records.Count} 个包，其中生效 {Records.Count(r => r.IsActive)} 个" +
                        (ExtRuntime.MirrorBase.Length > 0
                            ? $"，镜像源 {ExtRuntime.MirrorBase}（{ExtRuntime.MirrorSource}）"
                            : "，没有扩展声明镜像源"));
        }

        /// <summary>启用或禁用某个扩展；返回是否找到该扩展。</summary>
        public static bool SetEnabled(string id, bool enabled)
        {
            lock (SyncRoot)
            {
                var record = Records.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
                if (record is null)
                    return false;
                record.Enabled = enabled;
                Index[record.Id] = new ExtIndexItem
                {
                    Enabled = enabled,
                    InstallAt = record.InstallAt,
                    Source = record.Source
                };
                SaveIndex();
                ExtRuntime.Rebuild(Records);
            }
            Logger.Info($"扩展 {id} 已{(enabled ? "启用" : "禁用")}");
            return true;
        }

        /// <summary>卸载扩展：删除包目录（进回收站，失败回退永久删除）并清除索引项。</summary>
        public static bool Uninstall(string id)
        {
            lock (SyncRoot)
            {
                var record = Records.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
                if (record is null)
                    return false;
                // 先卸载代码扩展并等待程序集句柄释放，否则 Windows 会拒绝删除被加载的 dll
                MixinHost.Unload(record.Id, "卸载扩展");

                // 删除顺序：静默删除 → 挪进待删除区（下次启动清理）。
                // 不走回收站：回收站走 shell 的 SHFileOperation，遇到被占用的目录会弹
                // 「文件夹正在使用」对话框逼用户点「重试 / 取消」，把卸载变成需要人干预的阻塞操作；
                // 而 ALC 的 Unload 是异步的，dll 句柄常常要等进程重启才真正释放，
                // 这种情况下「卸载」对用户仍然应该是成功的，只是磁盘清理延后。
                bool removed = false;
                try
                {
                    Directory.Delete(PathUtils.RemoveSlashSuffix(record.Dir), true);
                    removed = true;
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, $"删除扩展目录失败，改走待删除区：{record.Dir}");
                }
                if (!removed)
                {
                    string trash = PathUtils.AddSlashSuffix(
                        StagingDir + TrashPrefix + record.Id + "-" + DateTime.Now.ToString("yyyyMMddHHmmss"));
                    try
                    {
                        DirectoryUtils.Create(StagingDir);
                        DirectoryUtils.Move(PathUtils.RemoveSlashSuffix(record.Dir), PathUtils.RemoveSlashSuffix(trash));
                        removed = true;
                        Logger.Info($"扩展目录仍被占用，已移到待删除区，下次启动清理：{trash}");
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, $"移动到待删除区失败：{record.Dir}");
                        return false;
                    }
                }
                Records.Remove(record);
                Index.Remove(record.Id);
                SaveIndex();
                ExtRuntime.Rebuild(Records);
            }
            Logger.Info($"扩展 {id} 已卸载");
            return true;
        }

        /// <summary>
        /// 从 zip 或已解压目录安装一个扩展包，返回其 id。
        /// 失败时抛出用户可读的中文异常；已存在同 id 的包一律拒绝（不覆盖用户数据）。
        /// </summary>
        public static string Install(string sourcePath)
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
                throw new Exception("未选择扩展包");
            bool isFolder = DirectoryUtils.Exists(sourcePath);
            bool isFile = FileUtils.Exists(sourcePath);
            if (!isFolder && !isFile)
                throw new Exception("扩展包不存在：" + sourcePath);

            DirectoryUtils.Create(RootDir);
            DirectoryUtils.Create(StagingDir);
            string staging = StagingDir + "install-" + Guid.NewGuid().ToString("N").Substring(0, 8) + @"\";

            try
            {
                string packageRoot;
                if (isFolder)
                {
                    if (!FileUtils.Exists(PathUtils.AddSlashSuffix(sourcePath) + ManifestFileName))
                        throw new Exception($"该文件夹里没有 {ManifestFileName}，不是扩展包");
                    DirectoryUtils.Copy(PathUtils.AddSlashSuffix(sourcePath), staging);
                    packageRoot = staging;
                }
                else
                {
                    string extension = PathUtils.GetExtension(sourcePath);
                    if (extension != PackageExtension && extension != "zip")
                        throw new Exception($"扩展包必须是 .{PackageExtension} 文件（兼容 .zip），或已解压的扩展文件夹");
                    FileUtils.ExtractToDirectory(sourcePath, staging);
                    packageRoot = ResolvePackageRoot(staging);
                }

                ValidatePackageContent(packageRoot);

                string manifestPath = PathUtils.AddSlashSuffix(packageRoot) + ManifestFileName;
                var manifest = ExtManifest.Parse(FileUtils.ReadAsString(manifestPath), out string error);
                if (manifest is null)
                    throw new Exception("清单校验未通过：" + error);

                // L1：入口程序集必须真实存在，且不得逃出包目录
                if (manifest.IsCodeLevel)
                {
                    string packageFull = Path.GetFullPath(packageRoot);
                    string entryFull = Path.GetFullPath(Path.Combine(packageFull, manifest.Entry.Replace('/', '\\')));
                    if (!PathUtils.IsParentOf(packageFull, entryFull))
                        throw new Exception("entry 指向扩展包之外，已拒绝安装");
                    if (!FileUtils.Exists(entryFull))
                        throw new Exception("缺少 entry 指向的程序集：" + manifest.Entry);
                }

                string target = RootDir + manifest.Id + @"\";
                if (DirectoryUtils.Exists(target))
                    throw new Exception($"已安装同 ID 的扩展（{manifest.Id}），请先卸载后再安装");

                DirectoryUtils.Move(PathUtils.RemoveSlashSuffix(packageRoot), PathUtils.RemoveSlashSuffix(target));

                Index[manifest.Id] = new ExtIndexItem
                {
                    Enabled = true,
                    InstallAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    Source = isFolder ? "folder" : "zip"
                };
                SaveIndex();
                Logger.Info($"已安装扩展 {manifest.Id}（{manifest.Name} {manifest.Version}）");
                Reload();
                return manifest.Id;
            }
            finally
            {
                try
                {
                    if (DirectoryUtils.Exists(staging))
                        DirectoryUtils.Delete(staging);
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, $"清理扩展安装临时目录失败：{staging}");
                }
            }
        }

        /// <summary>
        /// 从 zip 或已解压目录安装或覆盖更新一个扩展包，返回其 id。
        /// 与 Install 的区别：允许同 id 已存在，保留原启用状态与安装时间；用于官方补丁自动更新。
        /// </summary>
        public static string InstallOrUpdate(string sourcePath, string expectedId = null, string sourceLabel = "official-hotfix", string expectedVersion = null)
        {
            if (string.IsNullOrWhiteSpace(sourcePath))
                throw new Exception("未选择扩展包");
            bool isFolder = DirectoryUtils.Exists(sourcePath);
            bool isFile = FileUtils.Exists(sourcePath);
            if (!isFolder && !isFile)
                throw new Exception("扩展包不存在：" + sourcePath);

            DirectoryUtils.Create(RootDir);
            DirectoryUtils.Create(StagingDir);
            string staging = StagingDir + "update-" + Guid.NewGuid().ToString("N").Substring(0, 8) + @"\";

            try
            {
                string packageRoot;
                if (isFolder)
                {
                    if (!FileUtils.Exists(PathUtils.AddSlashSuffix(sourcePath) + ManifestFileName))
                        throw new Exception($"该文件夹里没有 {ManifestFileName}，不是扩展包");
                    DirectoryUtils.Copy(PathUtils.AddSlashSuffix(sourcePath), staging);
                    packageRoot = staging;
                }
                else
                {
                    string extension = PathUtils.GetExtension(sourcePath);
                    if (extension != PackageExtension && extension != "zip")
                        throw new Exception($"扩展包必须是 .{PackageExtension} 文件（兼容 .zip），或已解压的扩展文件夹");
                    FileUtils.ExtractToDirectory(sourcePath, staging);
                    packageRoot = ResolvePackageRoot(staging);
                }

                ValidatePackageContent(packageRoot);

                string manifestPath = PathUtils.AddSlashSuffix(packageRoot) + ManifestFileName;
                var manifest = ExtManifest.Parse(FileUtils.ReadAsString(manifestPath), out string error);
                if (manifest is null)
                    throw new Exception("清单校验未通过：" + error);
                if (!string.IsNullOrEmpty(expectedId) &&
                    !string.Equals(manifest.Id, expectedId, StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception($"扩展包 id（{manifest.Id}）与预期（{expectedId}）不一致，已拒绝更新");
                }
                if (!string.IsNullOrEmpty(expectedVersion) &&
                    !string.Equals(manifest.Version, expectedVersion, StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception($"扩展包版本（{manifest.Version}）与索引声明（{expectedVersion}）不一致，已拒绝更新");
                }

                if (manifest.IsCodeLevel)
                {
                    string packageFull = Path.GetFullPath(packageRoot);
                    string entryFull = Path.GetFullPath(Path.Combine(packageFull, manifest.Entry.Replace('/', '\\')));
                    if (!PathUtils.IsParentOf(packageFull, entryFull))
                        throw new Exception("entry 指向扩展包之外，已拒绝安装");
                    if (!FileUtils.Exists(entryFull))
                        throw new Exception("缺少 entry 指向的程序集：" + manifest.Entry);
                }

                string target = RootDir + manifest.Id + @"\";
                var existingRecord = Records.FirstOrDefault(r => string.Equals(r.Id, manifest.Id, StringComparison.OrdinalIgnoreCase));
                bool existed = DirectoryUtils.Exists(target);
                bool enabled = existingRecord?.Enabled ?? true;
                string installAt = existingRecord is not null && !string.IsNullOrEmpty(existingRecord.InstallAt)
                    ? existingRecord.InstallAt
                    : DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

                if (existed)
                {
                    // 先卸载 L1 并移走旧目录，再放入新包；失败时把旧目录挪回来
                    MixinHost.Unload(manifest.Id, "更新扩展");
                    string trash = StagingDir + TrashPrefix + manifest.Id + "-" + DateTime.Now.ToString("yyyyMMddHHmmssfff");
                    try
                    {
                        DirectoryUtils.Move(PathUtils.RemoveSlashSuffix(target), PathUtils.RemoveSlashSuffix(trash));
                    }
                    catch (Exception ex)
                    {
                        throw new Exception("无法替换已安装的扩展目录（可能被占用）：" + ex.Message, ex);
                    }
                    try
                    {
                        DirectoryUtils.Move(PathUtils.RemoveSlashSuffix(packageRoot), PathUtils.RemoveSlashSuffix(target));
                    }
                    catch
                    {
                        try
                        {
                            if (!DirectoryUtils.Exists(target))
                                DirectoryUtils.Move(PathUtils.RemoveSlashSuffix(trash), PathUtils.RemoveSlashSuffix(target));
                        }
                        catch (Exception restoreEx)
                        {
                            Logger.Warn(restoreEx, $"恢复旧扩展目录失败：{target}");
                        }
                        throw;
                    }
                    try
                    {
                        if (DirectoryUtils.Exists(trash))
                            DirectoryUtils.Delete(trash);
                    }
                    catch (Exception ex)
                    {
                        // 留待下次启动 CleanupTrash 清理
                        Logger.Warn(ex, $"清理扩展更新旧目录失败：{trash}");
                    }
                }
                else
                {
                    DirectoryUtils.Move(PathUtils.RemoveSlashSuffix(packageRoot), PathUtils.RemoveSlashSuffix(target));
                }

                // 重新扫描后再写索引：Reload 会从磁盘读取旧索引，因此随后用记录字段覆盖为新状态并落盘
                Reload();
                var updated = Records.FirstOrDefault(r => string.Equals(r.Id, manifest.Id, StringComparison.OrdinalIgnoreCase));
                if (updated is not null)
                {
                    updated.Enabled = enabled;
                    updated.Source = sourceLabel;
                    updated.InstallAt = installAt;
                    Index[manifest.Id] = new ExtIndexItem { Enabled = enabled, InstallAt = installAt, Source = sourceLabel };
                    ExtRuntime.Rebuild(Records);
                    SaveIndex();
                }
                Logger.Info($"已{(existed ? "更新" : "安装")}扩展 {manifest.Id}（{manifest.Name} {manifest.Version}）");
                return manifest.Id;
            }
            finally
            {
                try
                {
                    if (DirectoryUtils.Exists(staging))
                        DirectoryUtils.Delete(staging);
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, $"清理扩展更新临时目录失败：{staging}");
                }
            }
        }

        /// <summary>解析扩展包内的相对文件路径（如 hotfix 的补丁文件），并确认没有逃出包目录。</summary>
        public static string ResolvePackageFile(ExtRecord record, string relativePath, out string error)
        {
            error = null;
            if (record is null || record.Manifest is null)
            {
                error = "扩展清单不可用";
                return null;
            }
            string rootFull = Path.GetFullPath(record.Dir);
            string fileFull;
            try
            {
                fileFull = Path.GetFullPath(Path.Combine(rootFull, relativePath.Replace('/', '\\')));
            }
            catch (Exception ex)
            {
                error = "扩展包文件路径无效：" + ex.Message;
                return null;
            }
            if (!PathUtils.IsParentOf(rootFull, fileFull))
            {
                error = "扩展包文件路径位于扩展目录之外，已拒绝使用";
                return null;
            }
            if (!FileUtils.Exists(fileFull))
            {
                error = "扩展包内文件不存在：" + relativePath;
                return null;
            }
            return fileFull;
        }

        /// <summary>zip 里若套了一层同名目录，把内层当作包根。</summary>
        private static string ResolvePackageRoot(string staging)
        {
            if (FileUtils.Exists(PathUtils.AddSlashSuffix(staging) + ManifestFileName))
                return staging;
            var childDirs = DirectoryUtils.EnumerateDirectories(staging).ToList();
            if (childDirs.Count == 1 &&
                FileUtils.Exists(PathUtils.AddSlashSuffix(childDirs[0]) + ManifestFileName))
                return PathUtils.AddSlashSuffix(childDirs[0]);
            throw new Exception($"扩展包根目录缺少 {ManifestFileName}");
        }

        /// <summary>拒绝包内的 .so / .dylib / .node（E1 只接受纯数据包）。</summary>
        private static void ValidatePackageContent(string packageRoot)
        {
            foreach (string file in DirectoryUtils.EnumerateFiles(packageRoot, includeSubDirectories: true))
            {
                string extension = PathUtils.GetExtension(file);
                if (ForbiddenExtensions.Contains(extension))
                    throw new Exception($"扩展包内含不允许的本地库（.{extension}）：{PathUtils.GetLastPart(file)}");
            }
        }

        /// <summary>解析外部工具的可执行路径，并确认它没有逃出包目录。返回 null 表示不可执行。</summary>
        public static string ResolveToolPath(ExtRecord record, ExtToolDecl tool, out string error)
        {
            error = null;
            if (record is null || record.Manifest is null)
            {
                error = "扩展清单不可用";
                return null;
            }
            string rootFull = Path.GetFullPath(record.Dir);
            string toolFull;
            try
            {
                toolFull = Path.GetFullPath(Path.Combine(rootFull, tool.Path.Replace('/', '\\')));
            }
            catch (Exception ex)
            {
                error = "工具路径无效：" + ex.Message;
                return null;
            }
            if (!PathUtils.IsParentOf(rootFull, toolFull))
            {
                error = "工具路径位于扩展目录之外，已拒绝执行";
                return null;
            }
            if (!FileUtils.Exists(toolFull))
            {
                error = "工具文件不存在：" + tool.Path;
                return null;
            }
            return toolFull;
        }

        private static void LoadIndex()
        {
            if (!FileUtils.Exists(IndexPath))
                return;
            try
            {
                var root = JObject.Parse(FileUtils.ReadAsString(IndexPath));
                if (root["items"] is not JArray items)
                    return;
                foreach (var token in items)
                {
                    if (token is not JObject item)
                        continue;
                    string id = item["id"]?.ToString() ?? "";
                    if (string.IsNullOrEmpty(id))
                        continue;
                    Index[id] = new ExtIndexItem
                    {
                        Enabled = item["enabled"] is null || item["enabled"].Type == JTokenType.Null
                            ? true
                            : item["enabled"].Value<bool>(),
                        InstallAt = item["installAt"]?.ToString() ?? "",
                        Source = item["source"]?.ToString() ?? "local"
                    };
                }
            }
            catch (Exception ex)
            {
                // 索引损坏时按默认值处理，绝不因此删除用户已装的包
                Logger.Warn(ex, "扩展索引 extensions.json 解析失败，本次按默认启用状态处理");
            }
        }

        private static void SaveIndex()
        {
            try
            {
                var root = new JObject { ["schema"] = 1 };
                var items = new JArray();
                foreach (var record in Records)
                {
                    items.Add(new JObject
                    {
                        ["id"] = record.Id,
                        ["enabled"] = record.Enabled,
                        ["installAt"] = record.InstallAt,
                        ["source"] = record.Source
                    });
                }
                root["items"] = items;
                DirectoryUtils.Create(RootDir);
                FileUtils.WriteAtomic(IndexPath, root.ToString(Formatting.Indented));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "写入扩展索引 extensions.json 失败");
            }
        }

        private static string SafeCreationTime(string dir)
        {
            try
            {
                return Directory.GetCreationTime(dir).ToString("yyyy-MM-dd HH:mm:ss");
            }
            catch
            {
                return "";
            }
        }

        /// <summary>扩展目录是否已经初始化过（供页面判断是否需要补扫）。</summary>
        public static bool IsInitialized => _initialized;

        /// <summary>扩展根目录是否存在</summary>
        public static bool RootExists => DirectoryUtils.Exists(RootDir);
    }
}
