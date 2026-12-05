using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using MeloongCore;
using Newtonsoft.Json.Linq;

namespace PCL
{
    /// <summary>
    /// 游戏文件夹结构与实例内容库（PCL Store）。
    /// 结构读写见 ModMinecraft（GetFolderStructure / SetFolderStructure / DetectFolderStructure）。
    /// 本类负责 store 的目录骨架、内容寻址、硬链接与引用记录。
    /// 所有写操作都必须由用户显式触发，且只处理白名单目录中的只读资源文件（jar / zip / litemod）。
    /// </summary>
    public static class ModStore
    {
        public const string StoreFolderName = "store";
        public const string StructureMarkerName = "structure.json";
        public const string StructureVersion = "next-0.1";

        /// <summary>
        /// 调试开关：实例内容库（store）。开发版默认开启，其余渠道默认关闭。
        /// </summary>
        public static bool DebugStoreEnabled => Settings.Get<bool>("SystemDebugStore");

        /// <summary>
        /// 调试开关：启动参数编排（argfile / 参数来源分解）。
        /// </summary>
        public static bool DebugLaunchComposeEnabled => Settings.Get<bool>("SystemDebugLaunchCompose");

        /// <summary>
        /// 调试开关：AppCDS 类共享加速。
        /// </summary>
        public static bool DebugAppCdsEnabled => Settings.Get<bool>("SystemDebugAppCds");

        /// <summary>
        /// 调试开关：启动耗时记录。
        /// </summary>
        public static bool DebugTimelineEnabled => Settings.Get<bool>("SystemDebugTimeline");

        /// <summary>
        /// 弹窗中的选项标题（保持简短，避免在 400px 宽的选择弹窗中被省略）。
        /// </summary>
        public static string GetStructureTitle(int structure)
        {
            switch (structure)
            {
                case ModMinecraft.FolderStructureOfficial:
                    return "默认官方结构（关文件隔离）";
                case ModMinecraft.FolderStructureIndie:
                    return "普通目录（开文件隔离）";
                case ModMinecraft.FolderStructureNext:
                    return "Next-0.1 结构目录";
                default:
                    return "未知结构";
            }
        }

        /// <summary>
        /// 每个结构的完整说明，用于弹窗内悬停提示与二次确认文案。
        /// </summary>
        public static string GetStructureTooltip(int structure)
        {
            switch (structure)
            {
                case ModMinecraft.FolderStructureOfficial:
                    return "关闭文件隔离：所有版本共用同一个 mods、saves、config 等目录，与原版启动器行为一致。" + Environment.NewLine
                        + "适合只玩原版、不需要多版本共存的场景。";
                case ModMinecraft.FolderStructureIndie:
                    return "开启文件隔离：每个版本的 mods、saves、config 等文件独立存放在各自的版本文件夹中，互不干涉。" + Environment.NewLine
                        + "这是 PCL 长期以来的常见用法，适合多版本、多整合包共存。";
                case ModMinecraft.FolderStructureNext:
                    return "在普通目录（文件隔离）的基础上启用实例内容库 store：跨实例的重复只读文件只保留一份实体，其余位置通过硬链接复用；" + Environment.NewLine
                        + "同时为启动参数编排、classpath 缓存、AppCDS 预留结构。实验功能，可能导致游戏文件缺失。" + Environment.NewLine
                        + "切换本结构不会移动、删除任何既有文件，只改变启动器查找目录的方式。";
                default:
                    return "";
            }
        }

        /// <summary>
        /// 某个游戏根目录下的 store 目录（以 \ 结尾）。
        /// </summary>
        public static string GetStoreFolder(string mcFolder)
        {
            return Path.Combine(mcFolder, StoreFolderName) + @"\";
        }

        /// <summary>
        /// store 目录骨架是否已经建立。
        /// </summary>
        public static bool IsSkeletonReady(string mcFolder)
        {
            try
            {
                return File.Exists(Path.Combine(GetStoreFolder(mcFolder), StructureMarkerName));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "检查 store 结构标记失败");
                return false;
            }
        }

        /// <summary>
        /// 建立 store 目录骨架。只新增空目录与一个结构标记文件，不触碰任何既有游戏文件。
        /// </summary>
        public static bool EnsureSkeleton(string mcFolder, out string error)
        {
            error = null;
            try
            {
                if (string.IsNullOrWhiteSpace(mcFolder))
                {
                    error = "游戏文件夹路径为空";
                    return false;
                }
                string Root = GetStoreFolder(mcFolder);
                foreach (string Sub in new[] { "objects", "index", "refs", "cache", "tmp", "trash" })
                    Directory.CreateDirectory(Path.Combine(Root, Sub));

                string Marker = Path.Combine(Root, StructureMarkerName);
                if (!File.Exists(Marker))
                {
                    var Json = new StringBuilder();
                    Json.AppendLine("{");
                    Json.AppendLine($"  \"structure\": \"{StructureVersion}\",");
                    Json.AppendLine($"  \"created\": \"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\",");
                    Json.AppendLine("  \"note\": \"由 PCL Next 创建的结构标记；删除本文件不会影响游戏，只影响启动器对内容库的识别。\"");
                    Json.AppendLine("}");
                    File.WriteAllText(Marker, Json.ToString(), Encoding.UTF8);
                }
                Logger.Info($"已建立 Next-0.1 结构骨架：{Root}");
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Logger.Warn(ex, $"建立 Next-0.1 结构骨架失败：{mcFolder}");
                return false;
            }
        }

        #region 硬链接与文件标识

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        private static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        /// <summary>
        /// FILETIME 用两个 uint 表示。注意不能用 long：x64 下 long 按 8 字节对齐，
        /// 会在 dwFileAttributes 之后插入 4 字节 padding，导致后续所有字段错位
        /// （实测把 nNumberOfLinks 读成 1835008 这种垃圾值）。
        /// </summary>
        [StructLayout(LayoutKind.Sequential)]
        private struct FileTimeParts
        {
            public uint Low;
            public uint High;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ByHandleFileInformation
        {
            public uint FileAttributes;
            public FileTimeParts CreationTime;
            public FileTimeParts LastAccessTime;
            public FileTimeParts LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle hFile, out ByHandleFileInformation lpFileInformation);

        /// <summary>
        /// 在 linkPath 建立指向 existingPath 的硬链接。失败时返回 false 并给出原因，调用方负责回退。
        /// </summary>
        public static bool TryCreateHardLink(string linkPath, string existingPath, out string error)
        {
            error = null;
            try
            {
                string Folder = Path.GetDirectoryName(linkPath);
                if (!string.IsNullOrEmpty(Folder))
                    Directory.CreateDirectory(Folder);
                if (CreateHardLinkW(linkPath, existingPath, IntPtr.Zero))
                    return true;
                int Code = Marshal.GetLastWin32Error();
                error = new System.ComponentModel.Win32Exception(Code).Message + $"（错误码 {Code}）";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private struct FileIdentity
        {
            public uint Volume;
            public uint IndexHigh;
            public uint IndexLow;
            public uint Links;
            public bool Valid;
        }

        private static FileIdentity GetFileIdentity(string path)
        {
            var Result = new FileIdentity();
            try
            {
                using (var Handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (GetFileInformationByHandle(Handle, out ByHandleFileInformation Info))
                    {
                        Result.Volume = Info.VolumeSerialNumber;
                        Result.IndexHigh = Info.FileIndexHigh;
                        Result.IndexLow = Info.FileIndexLow;
                        Result.Links = Info.NumberOfLinks;
                        Result.Valid = true;
                    }
                }
            }
            catch
            {
                // 打不开（被独占占用等）就当作未知，调用方按“未链接”处理
            }
            return Result;
        }

        /// <summary>
        /// 两个路径是否指向同一份文件实体（同一卷同一文件索引）。用于判断是否已经链接到内容库。
        /// </summary>
        private static bool IsSameFile(string pathA, string pathB)
        {
            FileIdentity A = GetFileIdentity(pathA);
            FileIdentity B = GetFileIdentity(pathB);
            return A.Valid && B.Valid && A.Volume == B.Volume && A.IndexHigh == B.IndexHigh && A.IndexLow == B.IndexLow;
        }

        #endregion

        #region 内容寻址

        /// <summary>
        /// 流式计算文件的 SHA-1（小写十六进制）。不把文件整读进内存。
        /// </summary>
        public static string ComputeSha1(string filePath, CancellationToken ct = default)
        {
            using (var Stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1024 * 1024, FileOptions.SequentialScan))
            using (var Hash = SHA1.Create())
            {
                byte[] Buffer = new byte[1024 * 1024];
                int Read;
                while ((Read = Stream.Read(Buffer, 0, Buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    Hash.TransformBlock(Buffer, 0, Read, null, 0);
                }
                Hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return Convert.ToHexString(Hash.Hash).ToLowerInvariant();
            }
        }

        /// <summary>
        /// 某个 SHA-1 对应实体文件的完整路径。
        /// </summary>
        public static string GetObjectPath(string mcFolder, string sha1)
        {
            return Path.Combine(GetStoreFolder(mcFolder), "objects", sha1.Substring(0, 2), sha1);
        }

        #endregion

        #region 扫描

        /// <summary>只有这些目录下的这些扩展名会被内容库管理，其余一律不碰。</summary>
        private static readonly string[] ManagedSubFolders = { "mods", "resourcepacks", "shaderpacks" };
        private static readonly string[] ManagedExtensions = { ".jar", ".zip", ".litemod" };

        public sealed class StoreFileEntry
        {
            public string Path;
            public string RelativePath;
            public string InstanceKey;
            public string Type;
            public long Size;
            public string Sha1;
            public bool AlreadyLinked;
        }

        public sealed class StoreScanResult
        {
            public List<StoreFileEntry> Files = new List<StoreFileEntry>();
            public long TotalBytes;
            public long ReclaimBytes;
            public int DuplicateFiles;
            public int Skipped;
            public bool StoreReady;
            public List<string> Messages = new List<string>();
        }

        /// <summary>
        /// 只读扫描：枚举受管目录、计算哈希、统计可复用的重复副本。不修改任何文件。
        /// </summary>
        public static StoreScanResult Scan(string mcFolder, IProgress<string> progress = null, CancellationToken ct = default)
        {
            var Result = new StoreScanResult();
            mcFolder = PathUtils.AddSlashSuffix(mcFolder);
            Result.StoreReady = IsSkeletonReady(mcFolder);

            // 1. 枚举候选文件
            foreach (string VersionFolder in EnumerateInstanceFolders(mcFolder))
            {
                ct.ThrowIfCancellationRequested();
                string InstanceKey = GetInstanceKey(mcFolder, VersionFolder);
                foreach (string Type in ManagedSubFolders)
                {
                    string Folder = Path.Combine(VersionFolder, Type);
                    foreach (string FilePath in DirectoryUtils.EnumerateFiles(Folder, includeSubDirectories: true))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (!IsManagedExtension(FilePath))
                        {
                            Result.Skipped++;
                            continue;
                        }
                        long Size;
                        try
                        {
                            Size = new FileInfo(FilePath).Length;
                        }
                        catch
                        {
                            Result.Skipped++;
                            continue;
                        }
                        if (Size <= 0)
                        {
                            Result.Skipped++;
                            continue;
                        }
                        Result.Files.Add(new StoreFileEntry
                        {
                            Path = FilePath,
                            RelativePath = GetRelativePath(mcFolder, FilePath),
                            InstanceKey = InstanceKey,
                            Type = Type,
                            Size = Size
                        });
                        Result.TotalBytes += Size;
                    }
                }
            }

            // 2. 逐个计算哈希（按大小排序，先把小文件跑完，进度更有参考性）
            var Ordered = Result.Files.OrderBy(f => f.Size).ToList();
            int Index = 0;
            foreach (var Entry in Ordered)
            {
                ct.ThrowIfCancellationRequested();
                Index++;
                progress?.Report($"正在计算哈希 {Index}/{Ordered.Count}：{Entry.RelativePath}");
                try
                {
                    Entry.Sha1 = ComputeSha1(Entry.Path, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Entry.Sha1 = null;
                    Result.Skipped++;
                    Result.Messages.Add($"无法读取，已跳过：{Entry.RelativePath}（{ex.Message}）");
                }
            }
            Result.Files = Result.Files.Where(f => !string.IsNullOrEmpty(f.Sha1)).ToList();

            // 3. 标记已经是硬链接的文件
            string StoreObjects = Path.Combine(GetStoreFolder(mcFolder), "objects");
            foreach (var Entry in Result.Files)
            {
                FileIdentity Id = GetFileIdentity(Entry.Path);
                Entry.AlreadyLinked = Id.Valid && Id.Links > 1;
            }

            // 4. 统计同哈希分组：最终每组只留一份实体，其余都是可回收副本
            foreach (var Group in Result.Files.GroupBy(f => f.Sha1))
            {
                var List = Group.ToList();
                if (List.Count < 2)
                    continue;
                long Unit = List[0].Size;
                int Unlinked = List.Count(f => !f.AlreadyLinked);
                bool HasEntity = List.Any(f => f.AlreadyLinked);
                int ReclaimCount = HasEntity ? Unlinked : Math.Max(0, Unlinked - 1);
                if (ReclaimCount <= 0)
                    continue;
                Result.DuplicateFiles += ReclaimCount;
                Result.ReclaimBytes += Unit * ReclaimCount;
            }
            return Result;
        }

        private static IEnumerable<string> EnumerateInstanceFolders(string mcFolder)
        {
            var Versions = DirectoryUtils.GetInfo(Path.Combine(mcFolder, "versions"));
            if (!Versions.Exists)
                yield break;
            foreach (var VersionFolder in Versions.EnumerateDirectories())
                yield return VersionFolder.FullName;
        }

        private static string GetInstanceKey(string mcFolder, string versionFolder)
        {
            string Relative = GetRelativePath(mcFolder, versionFolder).TrimEnd('\\');
            using (var Hash = SHA1.Create())
            {
                byte[] Bytes = Hash.ComputeHash(Encoding.UTF8.GetBytes(Relative.ToLowerInvariant()));
                return Convert.ToHexString(Bytes).Substring(0, 16).ToLowerInvariant();
            }
        }

        private static string GetRelativePath(string root, string fullPath)
        {
            string Root = PathUtils.AddSlashSuffix(root);
            if (fullPath.StartsWith(Root, StringComparison.OrdinalIgnoreCase))
                return fullPath.Substring(Root.Length);
            return fullPath;
        }

        private static bool IsManagedExtension(string path)
        {
            string Ext = Path.GetExtension(path) ?? "";
            return ManagedExtensions.Any(e => string.Equals(e, Ext, StringComparison.OrdinalIgnoreCase));
        }

        #endregion

        #region 执行整理

        public sealed class StoreApplyResult
        {
            public int Linked;
            public int Copied;
            public int Failed;
            public long ReclaimedBytes;
            public List<string> Messages = new List<string>();
        }

        /// <summary>
        /// 执行整理：每个同哈希分组只保留一份实体（objects/），其余文件替换为指向实体的硬链接。
        /// 替换采用“先重命名到临时名 → 建链成功后再删除临时文件”的顺序，任何一步失败都会回滚，
        /// 不会出现文件被删掉却没有链接的情况。
        /// </summary>
        public static StoreApplyResult Apply(string mcFolder, StoreScanResult scan, IProgress<string> progress = null, CancellationToken ct = default)
        {
            var Result = new StoreApplyResult();
            mcFolder = PathUtils.AddSlashSuffix(mcFolder);
            if (!EnsureSkeleton(mcFolder, out string SkeletonError))
                throw new IOException("建立内容库骨架失败：" + SkeletonError);
            string Store = GetStoreFolder(mcFolder);
            string TempRoot = Path.Combine(Store, "tmp");
            Directory.CreateDirectory(TempRoot);

            var Groups = scan.Files.Where(f => !string.IsNullOrEmpty(f.Sha1)).GroupBy(f => f.Sha1).ToList();
            int Index = 0;
            foreach (var Group in Groups)
            {
                ct.ThrowIfCancellationRequested();
                Index++;
                var List = Group.ToList();
                string Sha1 = Group.Key;
                string ObjectPath = GetObjectPath(mcFolder, Sha1);
                progress?.Report($"正在整理 {Index}/{Groups.Count}：{Sha1.Substring(0, 8)}（{List.Count} 个文件）");

                bool HasObject = File.Exists(ObjectPath);
                if (HasObject)
                {
                    try
                    {
                        if (new FileInfo(ObjectPath).Length != List[0].Size)
                            HasObject = false;
                    }
                    catch
                    {
                        HasObject = false;
                    }
                }

                // 1. 确保实体存在
                if (!HasObject)
                {
                    var Source = List.FirstOrDefault(f => !f.AlreadyLinked)
                        ?? List.FirstOrDefault(f => !string.IsNullOrEmpty(f.Path) && File.Exists(f.Path));
                    if (Source is null)
                        continue;
                    if (!TryCreateHardLink(ObjectPath, Source.Path, out string LinkError))
                    {
                        try
                        {
                            string TempObject = Path.Combine(TempRoot, Guid.NewGuid().ToString("N") + ".tmp");
                            File.Copy(Source.Path, TempObject, true);
                            string Verify = ComputeSha1(TempObject, ct);
                            if (!string.Equals(Verify, Sha1, StringComparison.OrdinalIgnoreCase))
                            {
                                File.Delete(TempObject);
                                throw new IOException("复制后校验不一致");
                            }
                            Directory.CreateDirectory(Path.GetDirectoryName(ObjectPath));
                            if (File.Exists(ObjectPath))
                                File.Delete(ObjectPath);
                            File.Move(TempObject, ObjectPath);
                            Result.Copied++;
                            Result.Messages.Add($"实体复制入库（硬链接不可用：{LinkError}）：{Sha1.Substring(0, 8)}");
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            Result.Failed++;
                            Result.Messages.Add($"入库失败，已跳过该组：{Source.RelativePath}（{ex.Message}）");
                            continue;
                        }
                    }
                    else
                    {
                        Result.Messages.Add($"实体硬链接入库：{Sha1.Substring(0, 8)} ← {Source.RelativePath}");
                    }
                }

                // 2. 组内所有文件确保指向实体
                foreach (var Entry in List)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (IsSameFile(Entry.Path, ObjectPath))
                            continue;
                        string TempPath = Path.Combine(TempRoot, Guid.NewGuid().ToString("N") + ".bak");
                        File.Move(Entry.Path, TempPath);
                        if (!TryCreateHardLink(Entry.Path, ObjectPath, out string Error))
                        {
                            File.Move(TempPath, Entry.Path);
                            throw new IOException("建立硬链接失败，已回滚：" + Error);
                        }
                        File.Delete(TempPath);
                        Result.Linked++;
                        Result.ReclaimedBytes += Entry.Size;
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Result.Failed++;
                        Result.Messages.Add($"链接失败，已跳过：{Entry.RelativePath}（{ex.Message}）");
                    }
                }
            }

            try
            {
                WriteIndex(mcFolder, scan);
            }
            catch (Exception ex)
            {
                Result.Messages.Add("写入 index 失败：" + ex.Message);
            }
            try
            {
                WriteRefs(mcFolder, scan);
            }
            catch (Exception ex)
            {
                Result.Messages.Add("写入 refs 失败：" + ex.Message);
            }
            return Result;
        }

        /// <summary>
        /// 记录每个哈希的实体信息与来源。已有记录只追加新来源，保留首次记录时间。
        /// </summary>
        private static void WriteIndex(string mcFolder, StoreScanResult scan)
        {
            string IndexRoot = Path.Combine(GetStoreFolder(mcFolder), "index");
            foreach (var Group in scan.Files.GroupBy(f => f.Sha1))
            {
                string PathFile = Path.Combine(IndexRoot, Group.Key.Substring(0, 2), Group.Key + ".json");
                Directory.CreateDirectory(Path.GetDirectoryName(PathFile));
                JObject Json;
                if (File.Exists(PathFile))
                {
                    try
                    {
                        Json = JObject.Parse(File.ReadAllText(PathFile));
                    }
                    catch
                    {
                        Json = new JObject();
                    }
                }
                else
                {
                    Json = new JObject();
                }
                Json["sha1"] = Group.Key;
                Json["size"] = Group.First().Size;
                Json["type"] = Group.First().Type;
                if (Json["firstSeen"] is null)
                    Json["firstSeen"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                var Sources = Json["sources"] as JArray ?? new JArray();
                foreach (var Entry in Group)
                {
                    bool Exists = false;
                    foreach (var Item in Sources)
                    {
                        if (string.Equals(Item.ToString(), Entry.RelativePath, StringComparison.OrdinalIgnoreCase))
                        {
                            Exists = true;
                            break;
                        }
                    }
                    if (!Exists)
                        Sources.Add(Entry.RelativePath);
                }
                Json["sources"] = Sources;
                File.WriteAllText(PathFile, Json.ToString(Newtonsoft.Json.Formatting.Indented), new UTF8Encoding(false));
            }
        }

        /// <summary>
        /// 按实例记录它引用了哪些对象，供“清理未引用对象”和实例删除时回收使用。
        /// </summary>
        private static void WriteRefs(string mcFolder, StoreScanResult scan)
        {
            string RefsRoot = Path.Combine(GetStoreFolder(mcFolder), "refs");
            Directory.CreateDirectory(RefsRoot);
            foreach (var Group in scan.Files.GroupBy(f => f.InstanceKey))
            {
                string PathFile = Path.Combine(RefsRoot, Group.Key + ".json");
                var Files = new JObject();
                foreach (var Entry in Group)
                {
                    Files[Entry.RelativePath] = new JObject
                    {
                        ["sha1"] = Entry.Sha1,
                        ["size"] = Entry.Size,
                        ["mode"] = "link"
                    };
                }
                var Json = new JObject
                {
                    ["instance"] = Group.First().InstanceKey,
                    ["updated"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    ["files"] = Files
                };
                File.WriteAllText(PathFile, Json.ToString(Newtonsoft.Json.Formatting.Indented), new UTF8Encoding(false));
            }
        }

        #endregion
    }
}
