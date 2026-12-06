using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using MeloongCore;
using MeloongCore.Extensions;
using Microsoft.VisualBasic.CompilerServices;
using Newtonsoft.Json.Linq;
using PCLCS;

namespace PCL
{
    /// <summary>
    /// 实例级整合包在线更新。
    /// 只支持 CurseForge / Modrinth 来源且已开启版本隔离的实例。
    /// </summary>
    public static class ModModpackUpdate
    {
        /// <summary>实例设置侧栏中「保留文件」页的编号；需与 PageInstanceLeft 的 Tag 一致。</summary>
        public const int PageId = 7;

        private static readonly HashSet<string> KeepInPlace = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "backups",
            "PCL",
            "assets",
            "libraries",
            "runtime",
            "versions",
            "store",
            "logs",
            "crash-reports",
            "screenshots"
        };

        private static readonly string[] UserInfoFolders = { "saves" };

        private static readonly string[] UserInfoFiles =
        {
            "options.txt",
            "optionsof.txt",
            "servers.dat",
            "iris.properties",
            @"PCL\Setup.ini",
            @"PCL\Logo.png"
        };

        private static readonly string[] IgnorePreservePrefixes =
        {
            "PCL/",
            "backups/",
            "saves/",
            "logs/",
            "crash-reports/",
            "screenshots/",
            "cache/",
            "caches/",
            ".cache/",
            ".fabric/",
            ".mixin.out/",
            "downloads/",
            "avatar-cache/",
            "cosmetic-cache/",
            "structureCacheV1/",
            "temp/",
            "tmp/"
        };

        private static readonly string[] IgnorePreserveFiles =
        {
            "options.txt",
            "optionsof.txt",
            "servers.dat",
            "iris.properties",
            "session.lock"
        };

        #region 数据模型

        public enum PreserveState
        {
            Pending,
            Kept,
            Discarded
        }

        public sealed class PreserveEntry
        {
            public string Path;
            public long Size;
            public PreserveState State = PreserveState.Pending;
        }

        public sealed class UpdateState
        {
            public string InstanceName;
            public string VersionFolder;
            public string ContentRoot;
            public string StagingRoot;
            public string OldRoot;
            public string BuildRoot;
            public string UserInfoRoot;
            public string DownloadFile;
            public string FromVersion;
            public string ToVersion;
            public string Platform;
            public string ProjectId;
            public string VersionId;
            public DateTime CreatedAt;
            public bool Finished;
            public List<PreserveEntry> Files = new List<PreserveEntry>();

            public int PendingCount => Files.Count(f => f.State == PreserveState.Pending);
            public int KeptCount => Files.Count(f => f.State == PreserveState.Kept);
            public int DiscardedCount => Files.Count(f => f.State == PreserveState.Discarded);
        }

        public sealed class UpdateCheckResult
        {
            public ModModpack.ModpackSourceInfo Source;
            public ResourceVersion Latest;
            public string CurrentVersion;
            public string LatestVersion;
            public bool IsNewer;
        }

        private sealed class PackPlan
        {
            public string Kind;
            public string ArchiveBaseFolder;
            public JObject Json;
            public McVersion TargetVersion;
            public McComponents Components;
            public string OverridesFolder;
            public string ClientOverridesFolder;
            public List<string> OverrideRelativePaths = new List<string>();
            public List<int> CurseForgeFileIds = new List<int>();
            public List<int> CurseForgeOptionalIds = new List<int>();
            public List<ModNet.NetFile> FileList = new List<ModNet.NetFile>();
            public HashSet<string> ExpectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        #endregion

        #region 来源读取与版本检查

        /// <summary>读取实例安装时保存的整合包来源；没有来源信息时返回 false。</summary>
        public static bool TryGetSource(ModMinecraft.McInstance Instance, out ModModpack.ModpackSourceInfo Source)
        {
            Source = null;
            if (Instance is null)
                return false;
            string Ini = Path.Combine(Instance.PathVersion, @"PCL\Setup.ini");
            string PlatformText = ModBase.ReadIni(Ini, "VersionModpackSource", "").Trim();
            string ProjectId = ModBase.ReadIni(Ini, "VersionModpackId", "").Trim();
            if (string.IsNullOrEmpty(PlatformText) || string.IsNullOrEmpty(ProjectId))
                return false;
            if (!Enum.TryParse(PlatformText, true, out ResourcePlatforms Platform))
                return false;
            if (Platform != ResourcePlatforms.CurseForge && Platform != ResourcePlatforms.Modrinth)
                return false;
            Source = new ModModpack.ModpackSourceInfo()
            {
                Platform = Platform,
                ProjectId = ProjectId,
                VersionId = ModBase.ReadIni(Ini, "VersionModpackFileId", "").Trim(),
                VersionName = ModBase.ReadIni(Ini, "VersionModpackVersion", "").Trim()
            };
            return true;
        }

        /// <summary>查询该实例的最新整合包版本，必须在线程中执行。</summary>
        public static UpdateCheckResult CheckForUpdate(ModMinecraft.McInstance Instance)
        {
            if (!TryGetSource(Instance, out ModModpack.ModpackSourceInfo Source))
                throw new InvalidOperationException("该实例没有保存整合包来源信息（需要从 CurseForge / Modrinth 的资源页安装），无法在线更新。");

            List<ResourceVersion> Versions = ResourceVersion.FromProjectId(Source.ProjectId, Source.Platform, false);
            string McName = Instance?.Version?.VanillaName;
            ModLoaders InstanceLoaders = Instance?.Version?.ModLoaders ?? ModLoaders.None;
            List<ResourceVersion> Candidates = Versions.Where(v => v.DownloadAvailable && !string.IsNullOrEmpty(v.FileName))
                                                       .Where(v => string.IsNullOrEmpty(McName)
                                                                   || v.GameVersions is null || v.GameVersions.Count == 0
                                                                   || v.GameVersions.Any(g => string.Equals(g, McName, StringComparison.OrdinalIgnoreCase)
                                                                                              || g.StartsWith(McName + " ", StringComparison.OrdinalIgnoreCase)))
                                                       .Where(v =>
                                                       {
                                                           if (v.ModLoaders == ModLoaders.None || InstanceLoaders == ModLoaders.None)
                                                               return true;
                                                           return InstanceLoaders.Flags().Any(l => v.ModLoaders.HasFlagF(l));
                                                       })
                                                       .OrderByDescending(v => v.ReleaseDate)
                                                       .ToList();
            if (Candidates.Count == 0)
                throw new InvalidOperationException("没有找到与当前实例 Minecraft 版本 / 加载器匹配的可下载整合包版本。");

            ResourceVersion Latest = Candidates[0];
            bool IsNewer = !IsSameVersion(Latest, Source);
            return new UpdateCheckResult()
            {
                Source = Source,
                Latest = Latest,
                CurrentVersion = string.IsNullOrEmpty(Source.VersionName) ? "未知版本" : Source.VersionName,
                LatestVersion = !string.IsNullOrEmpty(Latest.Version) ? Latest.Version : Latest.Display,
                IsNewer = IsNewer
            };
        }

        private static bool IsSameVersion(ResourceVersion Latest, ModModpack.ModpackSourceInfo Source)
        {
            if (!string.IsNullOrEmpty(Source.VersionId) && string.Equals(Latest.Id, Source.VersionId, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!string.IsNullOrEmpty(Source.VersionName))
            {
                if (string.Equals(Latest.Version, Source.VersionName, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (string.Equals(Latest.Display, Source.VersionName, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        #endregion

        #region 启动更新

        /// <summary>
        /// 启动更新任务。返回 false 表示实例被占用或前置检查失败，错误已通过 UI 提示。
        /// 必须在 UI 线程调用。
        /// </summary>
        public static bool StartUpdate(ModMinecraft.McInstance Instance, UpdateCheckResult Check)
        {
            if (Instance?.Version is null)
                throw new InvalidOperationException("实例版本信息尚未加载完成，请稍后再试。");
            if (!PathUtils.IsSame(PathUtils.AddSlashSuffix(Instance.PathVersion), PathUtils.AddSlashSuffix(Instance.PathIndie)))
                throw new InvalidOperationException("当前游戏文件夹为默认官方结构（未开启版本隔离），整合包更新会移动整个游戏目录，已阻止操作。\n请在 设置 → 启动器 → 游戏文件夹 中切换为「普通目录」或「PCL Next 目录」后重试。");
            if (ModDownloadPolicy.RestrictMcDownload)
                throw new InvalidOperationException("为遵守相关法律法规，PCL Next 不再提供 MC 下载功能，非常抱歉 qwqwq……");
            if (ModMinecraft.McInstanceLock.IsLocked(Instance))
            {
                ModMain.Hint("该实例正在被修改或运行，暂时无法更新！", ModMain.HintType.Red);
                return false;
            }

            string Stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Path.GetFileNameWithoutExtension(Path.GetRandomFileName()).Substring(0, 4);
            string StagingRoot = Path.Combine(Instance.PathVersion, @"PCL\ModpackUpdate", Stamp) + @"\";
            string DownloadRoot = StagingRoot + @"download\";
            string ExtractRoot = StagingRoot + @"extract\";
            string BuildRoot = StagingRoot + @"build\";
            string OldRoot = StagingRoot + @"old\";
            string UserInfoRoot = StagingRoot + @"userinfo\";
            DirectoryUtils.Create(DownloadRoot);
            DirectoryUtils.Create(ExtractRoot);
            DirectoryUtils.Create(BuildRoot);
            DirectoryUtils.Create(OldRoot);
            DirectoryUtils.Create(UserInfoRoot);

            ModNet.NetFile PackFile = Check.Latest.ToNetFile(DownloadRoot, ResourceVersion.DownloadReason.Update);
            string PackPath = PackFile.LocalPath;
            string StagingRootFixed = StagingRoot;

            var State = new UpdateState()
            {
                InstanceName = Instance.Name,
                VersionFolder = PathUtils.AddSlashSuffix(Instance.PathVersion),
                ContentRoot = PathUtils.AddSlashSuffix(Instance.PathIndie),
                StagingRoot = StagingRootFixed,
                OldRoot = OldRoot,
                BuildRoot = BuildRoot,
                UserInfoRoot = UserInfoRoot,
                DownloadFile = PackPath,
                FromVersion = Check.CurrentVersion,
                ToVersion = Check.LatestVersion,
                Platform = Check.Source.Platform.ToString(),
                ProjectId = Check.Source.ProjectId,
                VersionId = Check.Latest.Id,
                CreatedAt = DateTime.Now,
                Finished = false
            };
            SaveState(State);

            PackPlan Plan = null;
            var Loaders = new List<ModLoader.LoaderBase>();
            Loaders.Add(new ModLoader.LoaderTask<string, int>("检查文件占用", Task => CheckFileLocks(Instance))
            {
                ProgressWeight = 0.2d
            });
            Loaders.Add(new ModNet.LoaderDownload("下载整合包", new[] { PackFile })
            {
                ProgressWeight = 8d
            });
            Loaders.Add(new ModLoader.LoaderTask<string, PackPlan>("校验整合包", Task =>
            {
                Plan = ParsePack(PackPath, ExtractRoot);
                Task.Output = Plan;
            })
            {
                ProgressWeight = 1d
            });
            Loaders.Add(new ModLoader.LoaderTask<string, int>("备份原整合包", Task =>
            {
                string Remark = $"整合包更新前自动备份（{Check.CurrentVersion} → {Check.LatestVersion}）";
                ModBackup.Create(ModBackup.ContextFromInstance(Instance), ModBackup.BackupKind.Modpack, ModBackup.BackupScope.Modpack,
                    Remark, false, null, Task.CreateCancellationToken(), Task.CreateSyncProgressProvider());
            })
            {
                ProgressWeight = 10d,
                Show = true
            });
            Loaders.Add(new ModLoader.LoaderTask<string, int>("备份用户信息", Task =>
            {
                BackupUserInfo(Instance, UserInfoRoot);
            })
            {
                ProgressWeight = 2d
            });
            Loaders.Add(new ModLoader.LoaderTask<string, int>("安装新整合包", Task =>
            {
                if (Plan is null)
                    throw new Exception("整合包校验未完成，无法继续安装。");
                InstallNewPack(Task, Instance, Plan, PackPath, ExtractRoot, BuildRoot);
            })
            {
                ProgressWeight = 30d
            });
            Loaders.Add(new ModLoader.LoaderTask<string, int>("应用更新", Task =>
            {
                ApplyUpdate(Instance, State);
            })
            {
                ProgressWeight = 12d,
                Show = true
            });
            Loaders.Add(new ModLoader.LoaderTask<string, int>("生成保留文件清单", Task =>
            {
                BuildPreserveList(Instance, State);
            })
            {
                ProgressWeight = 1d
            });
            Loaders.Add(new ModLoader.LoaderTask<string, int>("完成更新", Task =>
            {
                FinalizeUpdate(Instance, Check, State);
            })
            {
                ProgressWeight = 0.2d
            });

            var Loader = new ModLoader.LoaderCombo<string>("整合包更新：" + Instance.Name, Loaders)
            {
                OnStateChanged = new Action<ModLoader.LoaderBase>(Current =>
                {
                    switch (Current.State)
                    {
                        case ModBase.LoadState.Finished:
                            {
                                ModMain.Hint("整合包更新完成！", ModMain.HintType.Green);
                                break;
                            }
                        case ModBase.LoadState.Failed:
                            {
                                Logger.Error(Current.Error, "整合包更新失败", LogBehavior.Alert);
                                break;
                            }
                        case ModBase.LoadState.Canceled:
                            {
                                ModMain.Hint("整合包更新已取消。", ModMain.HintType.Blue);
                                break;
                            }
                    }
                })
            };

            var Worker = new RedoableWorker(() => Loader.WaitForExit(Instance.PathVersion));
            if (!ModMinecraft.McInstanceLock.TryAcquire(Worker, Instance.PathVersion))
            {
                ModMain.Hint("该实例正在被其他任务占用，暂时无法更新！", ModMain.HintType.Red);
                try
                {
                    DirectoryUtils.Delete(StagingRoot);
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "清理未启动的整合包更新临时目录失败");
                }
                return false;
            }
            Worker.Stopped += () => ModBase.RunInUi(() =>
            {
                ModLoader.LoaderFolderRun(ModMinecraft.McInstanceListLoader, ModMinecraft.McFolderSelected,
                    ModLoader.LoaderFolderRunType.ForceRun, MaxDepth: 1, ExtraPath: @"versions\");
                if (PageInstanceLeft.Instance is not null && PathUtils.IsSame(PageInstanceLeft.Instance.PathVersion, Instance.PathVersion))
                {
                    try
                    {
                        PageInstanceLeft.Instance = new ModMinecraft.McInstance(Instance.PathVersion).Load();
                        ModMain.FrmInstanceOverall?.Reload();
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "更新后刷新实例对象失败");
                    }
                }
                PageInstanceLeft.FrmInstancePreserve?.RefreshAll();
                if (State.Finished && State.Files.Count > 0)
                {
                    try
                    {
                        if (ModMain.MyMsgBox($"整合包更新完成，有 {State.Files.Count} 个文件没有被新整合包覆盖。{Environment.NewLine}是否现在处理这些文件？",
                                "整合包更新", "查看未更新文件", "稍后") == 1)
                            ModMain.FrmMain.PageChange((FormMain.PageStackData)FormMain.PageType.InstanceSetup, (FormMain.PageSubType)ModModpackUpdate.PageId);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "提示查看未更新文件失败");
                    }
                }
            });
            Worker.Start();
            ModLoader.LoaderTaskbarAdd(Loader);
            ModMain.FrmMain.BtnExtraDownload.ShowRefresh();
            ModMain.FrmMain.BtnExtraDownload.Ribble();
            return true;
        }

        private static int CheckFileLocks(ModMinecraft.McInstance Instance)
        {
            string Saves = Path.Combine(Instance.PathIndie, "saves");
            if (DirectoryUtils.Exists(Saves))
            {
                foreach (string Folder in DirectoryUtils.EnumerateDirectories(Saves))
                {
                    string LockFile = Path.Combine(Folder, "session.lock");
                    if (FileUtils.Exists(LockFile) && !FileUtils.IsAvailable(LockFile))
                        throw new InvalidOperationException($"存档正在被其他程序占用，无法更新：{Path.GetFileName(Folder)}");
                }
            }
            return 0;
        }

        #endregion

        #region 整合包解析

        private static PackPlan ParsePack(string PackPath, string ExtractRoot)
        {
            var Plan = new PackPlan();
            using (ZipArchive Archive = FileUtils.OpenZip(PackPath))
            {
                Plan.ArchiveBaseFolder = DetectArchiveBaseFolder(Archive);
                if (Archive.GetEntry(Plan.ArchiveBaseFolder + "modrinth.index.json") is not null)
                {
                    Plan.Kind = "Modrinth";
                    Plan.Json = (JObject)Archive.GetEntry(Plan.ArchiveBaseFolder + "modrinth.index.json").Open().ReadString(Encoding.UTF8).DeserializeJson();
                    ParseModrinthPlan(Plan);
                }
                else if (Archive.GetEntry(Plan.ArchiveBaseFolder + "manifest.json") is not null)
                {
                    Plan.Json = (JObject)Archive.GetEntry(Plan.ArchiveBaseFolder + "manifest.json").Open().ReadString(Encoding.UTF8).DeserializeJson();
                    if (Plan.Json["addons"] is not null)
                        throw new InvalidOperationException("该整合包是 MCBBS 格式，不支持在线更新。");
                    Plan.Kind = "CurseForge";
                    ParseCurseForgePlan(Plan);
                }
                else
                {
                    throw new InvalidOperationException("无法识别该整合包的类型，仅支持 CurseForge / Modrinth 整合包在线更新。");
                }

                // 记录 overrides 中的文件，安装完成后用它校验完整性
                foreach (ZipArchiveEntry Entry in Archive.Entries)
                {
                    string EntryName = Entry.FullName.Replace('\\', '/');
                    if (EntryName.EndsWith("/", StringComparison.Ordinal)) continue;
                    foreach (string Prefix in new[] { Plan.OverridesFolder, Plan.ClientOverridesFolder })
                    {
                        if (string.IsNullOrEmpty(Prefix)) continue;
                        if (!EntryName.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) continue;
                        string Relative = EntryName.Substring(Prefix.Length);
                        if (string.IsNullOrEmpty(Relative)) continue;
                        Plan.OverrideRelativePaths.Add(Relative);
                        Plan.ExpectedPaths.Add(Relative);
                        break;
                    }
                }
                Plan.OverrideRelativePaths = Plan.OverrideRelativePaths.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            }
            DirectoryUtils.Create(ExtractRoot);
            return Plan;
        }

        private static string DetectArchiveBaseFolder(ZipArchive Archive)
        {
            if (Archive.GetEntry("manifest.json") is not null || Archive.GetEntry("modrinth.index.json") is not null)
                return "";
            var Roots = Archive.Entries.Select(e => e.FullName.Replace('\\', '/'))
                              .Where(n => n.Contains('/'))
                              .Select(n => n.Substring(0, n.IndexOf('/')))
                              .Distinct(StringComparer.OrdinalIgnoreCase)
                              .ToList();
            if (Roots.Count == 1)
            {
                string Prefix = Roots[0] + "/";
                if (Archive.GetEntry(Prefix + "manifest.json") is not null || Archive.GetEntry(Prefix + "modrinth.index.json") is not null)
                    return Prefix;
            }
            throw new InvalidOperationException("整合包压缩包结构不受支持（无法定位 manifest.json / modrinth.index.json）。");
        }

        private static void ParseCurseForgePlan(PackPlan Plan)
        {
            JToken Minecraft = Plan.Json["minecraft"];
            if (Minecraft?["version"] is null)
                throw new InvalidOperationException("CurseForge 整合包未提供 Minecraft 版本信息。");
            Plan.TargetVersion = new McVersion(Minecraft["version"].ToString());
            foreach (JToken Entry in Minecraft["modLoaders"] ?? new JArray())
            {
                string Id = (Entry["id"] ?? "").ToString().ToLowerInvariant();
                if (Id.StartsWith("forge-"))
                {
                    if (Id.Contains("recommended"))
                        throw new InvalidOperationException("该整合包版本过老，不支持在线更新。");
                    Plan.TargetVersion.ModLoaderVersions[ModLoaders.Forge] = Id.Substring("forge-".Length);
                }
                else if (Id.StartsWith("neoforge-"))
                {
                    Plan.TargetVersion.ModLoaderVersions[ModLoaders.NeoForge] = Id.Substring("neoforge-".Length);
                }
                else if (Id.StartsWith("fabric-"))
                {
                    Plan.TargetVersion.ModLoaderVersions[ModLoaders.Fabric] = Id.Substring("fabric-".Length);
                }
                else if (!string.IsNullOrEmpty(Id))
                {
                    NotifyIncompatibleLoader(Id);
                }
            }
            string Overrides = (Plan.Json["overrides"] ?? "overrides").ToString();
            if (string.IsNullOrEmpty(Overrides) || Overrides == "." || Overrides == "./")
                Overrides = "";
            Plan.OverridesFolder = Plan.ArchiveBaseFolder + (string.IsNullOrEmpty(Overrides) ? "" : Overrides.Trim('/') + "/");
            Plan.ClientOverridesFolder = "";

            foreach (JToken ModEntry in Plan.Json["files"] ?? new JArray())
            {
                if (ModEntry["fileID"] is null)
                    continue;
                int FileId = ModEntry["fileID"].ToObject<int>();
                Plan.CurseForgeFileIds.Add(FileId);
                if (ModEntry["required"] is not null && !ModEntry["required"].ToObject<bool>())
                    Plan.CurseForgeOptionalIds.Add(FileId);
            }
            Plan.Components = new McComponents(Plan.TargetVersion.VanillaName, Plan.TargetVersion.ModLoaderVersions);
        }

        private static void ParseModrinthPlan(PackPlan Plan)
        {
            JToken Dependencies = Plan.Json["dependencies"];
            if (Dependencies?["minecraft"] is null)
                throw new InvalidOperationException("Modrinth 整合包未提供 Minecraft 版本信息。");
            Plan.TargetVersion = new McVersion("Unknown");
            foreach (JProperty Entry in Dependencies)
            {
                switch (Entry.Name.ToLowerInvariant())
                {
                    case "minecraft":
                        Plan.TargetVersion.VanillaName = Entry.Value.ToString();
                        break;
                    case "forge":
                        Plan.TargetVersion.ModLoaderVersions[ModLoaders.Forge] = Entry.Value.ToString();
                        break;
                    case "neoforge":
                    case "neo-forge":
                        Plan.TargetVersion.ModLoaderVersions[ModLoaders.NeoForge] = Entry.Value.ToString();
                        break;
                    case "fabric-loader":
                        Plan.TargetVersion.ModLoaderVersions[ModLoaders.Fabric] = Entry.Value.ToString();
                        break;
                    default:
                        NotifyIncompatibleLoader(Entry.Name);
                        break;
                }
            }
            Plan.OverridesFolder = Plan.ArchiveBaseFolder + "overrides/";
            Plan.ClientOverridesFolder = Plan.ArchiveBaseFolder + "client-overrides/";
            Plan.Components = new McComponents(Plan.TargetVersion.VanillaName, Plan.TargetVersion.ModLoaderVersions);
        }

        private static void NotifyIncompatibleLoader(string LoaderName)
        {
            if (ModMain.MyMsgBox($"整合包中存在不兼容的加载器：{LoaderName}{Environment.NewLine}如果你知道如何手动安装它，可以先选择跳过，然后在更新结束后手动安装。",
                    "不兼容的加载器", "取消", $"不安装 {LoaderName} 并继续") == 1)
                throw new OperationCanceledException();
        }

        #endregion

        #region 临时目录构建新版本

        /// <summary>
        /// 把整合包 overrides 原样复制进临时构建目录。
        /// 不能复用 ModModpack.CopyOverrideDirectory：它会按全局游戏文件夹结构改写目标路径，
        /// 还会顺手改写 PCL\Setup.ini，那是安装新实例的逻辑，不是更新暂存目录该做的事。
        /// </summary>
        private static void CopyOverrideToBuild(string OverridesFolder, string BuildRoot)
        {
            OverridesFolder = PathUtils.AddSlashSuffix(OverridesFolder);
            if (!DirectoryUtils.Exists(OverridesFolder))
            {
                Logger.Info($"整合包中没有覆写文件夹：{OverridesFolder}");
                return;
            }
            Logger.Info($"复制整合包覆写文件夹：{OverridesFolder} → {BuildRoot}");
            DirectoryUtils.Copy(OverridesFolder, BuildRoot);
        }

        private static void InstallNewPack(ModLoader.LoaderTask<string, int> Task, ModMinecraft.McInstance Instance,
            PackPlan Plan, string PackPath, string ExtractRoot, string BuildRoot)
        {
            CancellationToken Token = Task.CreateCancellationToken();
            DirectoryUtils.Delete(ExtractRoot);
            DirectoryUtils.Delete(BuildRoot);
            DirectoryUtils.Create(ExtractRoot);
            DirectoryUtils.Create(BuildRoot);

            // 第一阶段：解压 + 复制 overrides + 取得下载清单
            var PrepLoaders = new List<ModLoader.LoaderBase>();
            PrepLoaders.Add(new ModLoader.LoaderTask<string, int>("解压整合包", SubTask =>
            {
                FileUtils.ExtractToDirectory(PackPath, ExtractRoot, SubTask.CreateCancellationToken(),
                    SubTask.CreateSyncProgressProvider(ToPercentage: 0.7d));
                CopyOverrideToBuild(ExtractRoot + Plan.OverridesFolder, BuildRoot);
                if (!string.IsNullOrEmpty(Plan.ClientOverridesFolder))
                    CopyOverrideToBuild(ExtractRoot + Plan.ClientOverridesFolder, BuildRoot);
            })
            {
                ProgressWeight = 1d
            });
            PrepLoaders.Add(new ModLoader.LoaderTask<string, List<ModNet.NetFile>>("获取整合包下载列表", SubTask =>
            {
                SubTask.Output = Plan.Kind == "CurseForge" ? BuildCurseForgeFileList(Plan, BuildRoot) : BuildModrinthFileList(Plan, BuildRoot);
                Plan.FileList = SubTask.Output;
            })
            {
                ProgressWeight = Plan.Kind == "CurseForge" ? Math.Max(1d, Plan.CurseForgeFileIds.Count / 10d) : 1d
            });

            var PrepCombo = new ModLoader.LoaderCombo<string>("准备整合包文件", PrepLoaders);
            try
            {
                PrepCombo.WaitForExit(LoaderToSyncProgress: Task, c: Token);
            }
            catch
            {
                PrepCombo.Cancel();
                throw;
            }

            // 第二阶段：下载文件 + 安装 MC / 加载器 + 校验
            var InstallLoaders = new List<ModLoader.LoaderBase>();
            foreach (IGrouping<string, ModNet.NetFile> Group in Plan.FileList.GroupBy(File => GetDownloadGroup(File.LocalPath)))
            {
                InstallLoaders.Add(new ModNet.LoaderDownload($"{Group.Key}（{Group.Count()} 个）", Group.ToList())
                {
                    ProgressWeight = Group.Count() * 1.5d
                });
            }
            List<ModLoader.LoaderBase> MergeLoaders = ModDownloadLib.McInstallLoadersGet(new ModDownloadLib.McInstallRequest()
            {
                NewInstanceName = Instance.Name,
                InstanceFolder = BuildRoot,
                Components = Plan.Components
            });
            InstallLoaders.AddRange(MergeLoaders);
            InstallLoaders.Add(new ModLoader.LoaderTask<string, int>("校验新整合包", SubTask =>
            {
                VerifyBuild(BuildRoot, Instance.Name, Plan);
            })
            {
                ProgressWeight = 0.5d
            });

            var InstallCombo = new ModLoader.LoaderCombo<string>("安装新整合包文件", InstallLoaders);
            try
            {
                InstallCombo.WaitForExit(LoaderToSyncProgress: Task, c: Token);
            }
            catch
            {
                InstallCombo.Cancel();
                throw;
            }
        }

        private static List<ModNet.NetFile> BuildCurseForgeFileList(PackPlan Plan, string BuildRoot)
        {
            var Result = new List<ModNet.NetFile>();
            if (Plan.CurseForgeFileIds.Count == 0)
                return Result;

            JArray Data = (JArray)ModDownload.DlModRequest("https://api.curseforge.com/v1/mods/files", HttpMethod.Post,
                "{\"fileIds\": [" + Plan.CurseForgeFileIds.Join(",") + "]}", "application/json")["data"];
            if (Data.Count < Plan.CurseForgeFileIds.Count)
            {
                var MissingIds = Plan.CurseForgeFileIds.Except(Data.Select(j => j["id"].ToObject<int>())).ToList();
                var Missings = MissingIds.Select<int, (int ProjectId, int FileId)>(id =>
                {
                    JToken Entry = Plan.Json["files"].AsEnumerable().First(f => f["fileID"].ToObject<int>() == id);
                    return (Entry["projectID"].ToObject<int>(), id);
                }).ToList();
                var MissingDesc = new List<string>();
                List<ResourceProject> Projects;
                try
                {
                    Projects = ResourceProject.FromProjectIds(Missings.Select(e => e.ProjectId.ToString()), ResourcePlatforms.CurseForge).ToList();
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "获取缺失的整合包工程信息失败");
                    Projects = new List<ResourceProject>();
                }
                foreach ((int ProjectId, int FileId) Missing in Missings)
                {
                    ResourceProject Project = Projects.FirstOrDefault(p => Conversions.ToDouble(p.Id) == Missing.ProjectId);
                    MissingDesc.Add(Project is null
                        ? $"未知 CurseForge 项目 (项目 ID {Missing.ProjectId}，文件 ID {Missing.FileId})"
                        : $"{Project.TranslatedName} (文件 ID {Missing.FileId})");
                }
                if (ModMain.MyMsgBox($"未找到该整合包所需的以下内容，它们可能已被原作者删除：{Environment.NewLine}- {MissingDesc.Join(Environment.NewLine + "- ")}{Environment.NewLine}{Environment.NewLine}是否继续更新？缺失这些内容可能导致整合包出现异常！",
                        "整合包内容缺失", "继续", "取消", IsWarn: true) == 2)
                    throw new OperationCanceledException();
            }

            foreach (JToken ModJson in Data)
            {
                int Id = ModJson["id"].ToObject<int>();
                if (Plan.CurseForgeOptionalIds.Contains(Id))
                {
                    if (ModMain.MyMsgBox("是否要下载整合包中的可选文件 " + ModJson["displayName"] + "？", "下载可选文件", "是", "否") == 2)
                        continue;
                }
                string TargetFolder;
                ResourceTypes Type;
                if (ModJson["modules"]?.Any() == true)
                {
                    var ModuleNames = ((JArray)ModJson["modules"]).Select(l => l["name"].ToString()).ToList();
                    if (ModuleNames.Contains("META-INF") || ModuleNames.Contains("mcmod.info") || ModuleNames.Contains("fabric.mod.json") ||
                        (ModJson["fileName"]?.ToString().EndsWith(".jar", StringComparison.OrdinalIgnoreCase)).GetValueOrDefault())
                    {
                        TargetFolder = "mods";
                        Type = ResourceTypes.Mod;
                    }
                    else if (ModuleNames.Contains("pack.mcmeta"))
                    {
                        TargetFolder = "resourcepacks";
                        Type = ResourceTypes.ResourcePack;
                    }
                    else if (ModuleNames.Contains("shaders"))
                    {
                        TargetFolder = "shaderpacks";
                        Type = ResourceTypes.Shader;
                    }
                    else
                    {
                        TargetFolder = "saves";
                        Type = ResourceTypes.Map;
                    }
                }
                else
                {
                    TargetFolder = "mods";
                    Type = ResourceTypes.Mod;
                }
                ResourceVersion Version = ResourceVersion.FromPlatformJson((JObject)ModJson, Type);
                if (!Version.DownloadAvailable)
                    continue;
                ModNet.NetFile File = Version.ToNetFile(PathUtils.AddSlashSuffix(Path.Combine(BuildRoot, TargetFolder)),
                    ResourceVersion.DownloadReason.ModPack, Plan.TargetVersion.VanillaName, Plan.TargetVersion.ModLoaders);
                Result.Add(File);
                Plan.ExpectedPaths.Add(TargetFolder + "/" + Path.GetFileName(File.LocalPath));
            }
            return Result;
        }

        private static List<ModNet.NetFile> BuildModrinthFileList(PackPlan Plan, string BuildRoot)
        {
            var Result = new List<ModNet.NetFile>();
            foreach (JToken File in Plan.Json["files"] ?? new JArray())
            {
                if (File["env"] is not null)
                {
                    string Client = File["env"]["client"]?.ToString() ?? "";
                    if (Client == "unsupported")
                        continue;
                    if (Client == "optional" &&
                        ModMain.MyMsgBox("是否要下载可选文件 " + PathUtils.GetLastPart(File["path"].ToString()) + "？", "下载可选文件", "是", "否") == 2)
                        continue;
                }
                var Urls = File["downloads"].SelectMany(t => ResourceVersion.ParseCurseForgeDownloadUrls(t.ToString())).ToList();
                Urls.AddRange(Urls.Select(u => ModDownload.DlSourceModGet(u)).ToList());
                Urls = ResourceVersion.ParseModrinthTrackArguments(Urls, ResourceVersion.DownloadReason.ModPack,
                    Plan.TargetVersion.VanillaName, Plan.TargetVersion.ModLoaders).Distinct().ToList();
                string Relative = File["path"].ToString().TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/');
                string TargetPath = Path.Combine(BuildRoot, Relative.Replace('/', Path.DirectorySeparatorChar));
                if (!PathUtils.IsParentOf(BuildRoot, TargetPath))
                    throw new InvalidOperationException($"整合包的文件路径超出了版本文件夹：{Relative}");
                Result.Add(new ModNet.NetFile(Urls, TargetPath, new FileChecker() { Hash = File["hashes"]["sha1"].ToString() }, true));
                Plan.ExpectedPaths.Add(Relative);
            }
            return Result;
        }

        private static string GetDownloadGroup(string LocalPath)
        {
            string Folder = Path.GetFileName(Path.GetDirectoryName(LocalPath) ?? "");
            switch (Folder.ToLowerInvariant())
            {
                case "mods":
                    return "下载 Mod";
                case "resourcepacks":
                    return "下载资源包";
                case "shaderpacks":
                    return "下载光影包";
                case "saves":
                    return "下载地图";
                default:
                    return "下载整合包文件";
            }
        }

        private static void VerifyBuild(string BuildRoot, string InstanceName, PackPlan Plan)
        {
            string JsonPath = Path.Combine(BuildRoot, InstanceName + ".json");
            if (!FileUtils.Exists(JsonPath))
                throw new Exception("新整合包安装后缺少版本 JSON，更新已中止。");
            var Missing = Plan.ExpectedPaths.Where(p => !FileUtils.Exists(Path.Combine(BuildRoot, p.Replace('/', Path.DirectorySeparatorChar)))).ToList();
            if (Missing.Count > 0)
                throw new Exception($"新整合包文件不完整，缺少 {Missing.Count} 个文件，例如：{Missing[0]}");
        }

        #endregion

        #region 备份用户信息

        private static void BackupUserInfo(ModMinecraft.McInstance Instance, string UserInfoRoot)
        {
            string ContentRoot = PathUtils.AddSlashSuffix(Instance.PathIndie);
            foreach (string Folder in UserInfoFolders)
            {
                string Source = Path.Combine(ContentRoot, Folder);
                if (DirectoryUtils.Exists(Source))
                    DirectoryUtils.Copy(Source, Path.Combine(UserInfoRoot, Folder));
            }
            foreach (string File in UserInfoFiles)
            {
                string Source = Path.Combine(ContentRoot, File.Replace('/', Path.DirectorySeparatorChar));
                if (FileUtils.Exists(Source))
                    FileUtils.Copy(Source, Path.Combine(UserInfoRoot, File.Replace('/', Path.DirectorySeparatorChar)));
            }
        }

        private static void RestoreUserInfo(UpdateState State)
        {
            foreach (string Folder in UserInfoFolders)
            {
                string Source = Path.Combine(State.UserInfoRoot, Folder);
                if (DirectoryUtils.Exists(Source))
                    DirectoryUtils.Copy(Source, Path.Combine(State.ContentRoot, Folder));
            }
            foreach (string File in UserInfoFiles)
            {
                string Source = Path.Combine(State.UserInfoRoot, File.Replace('/', Path.DirectorySeparatorChar));
                if (FileUtils.Exists(Source))
                    FileUtils.Copy(Source, Path.Combine(State.ContentRoot, File.Replace('/', Path.DirectorySeparatorChar)));
            }
        }

        #endregion

        #region 应用更新与回滚

        private static void ApplyUpdate(ModMinecraft.McInstance Instance, UpdateState State)
        {
            var Moved = new List<string>();
            var Copied = new List<string>();
            try
            {
                // 移动前先确认所有待移动文件都可用，避免搬到一半才发现被占用
                CheckContentAvailability(State.ContentRoot);
                Moved = MoveOldContent(State);
                Copied = CopyBuildToContent(State);
                RestoreUserInfo(State);
                Logger.Info($"整合包更新已应用：移动 {Moved.Count} 项，复制 {Copied.Count} 个文件");
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "整合包更新应用阶段失败，开始回滚");
                RollbackApply(State, Moved, Copied);
                throw new Exception("整合包更新失败，已回滚到更新前状态。", ex);
            }
        }

        private static void CheckContentAvailability(string ContentRoot)
        {
            foreach (string Dir in DirectoryUtils.EnumerateDirectories(ContentRoot))
            {
                string Name = Path.GetFileName(Dir);
                if (KeepInPlace.Contains(Name))
                    continue;
                foreach (string File in DirectoryUtils.EnumerateFiles(Dir, true))
                {
                    if (!FileUtils.IsAvailable(File))
                        throw new IOException($"文件正在被占用，无法更新：{File}");
                }
            }
            foreach (string File in DirectoryUtils.EnumerateFiles(ContentRoot, false))
            {
                if (KeepInPlace.Contains(Path.GetFileName(File)))
                    continue;
                if (!FileUtils.IsAvailable(File))
                    throw new IOException($"文件正在被占用，无法更新：{File}");
            }
        }

        private static List<string> MoveOldContent(UpdateState State)
        {
            var Moved = new List<string>();
            foreach (string Dir in DirectoryUtils.EnumerateDirectories(State.ContentRoot))
            {
                string Name = Path.GetFileName(Dir);
                if (KeepInPlace.Contains(Name))
                    continue;
                DirectoryUtils.Move(Dir, Path.Combine(State.OldRoot, Name));
                Moved.Add(Name);
            }
            foreach (string File in DirectoryUtils.EnumerateFiles(State.ContentRoot, false))
            {
                string Name = Path.GetFileName(File);
                if (KeepInPlace.Contains(Name))
                    continue;
                FileUtils.Move(File, Path.Combine(State.OldRoot, Name));
                Moved.Add(Name);
            }
            return Moved;
        }

        private static List<string> CopyBuildToContent(UpdateState State)
        {
            var Copied = new List<string>();
            foreach (string Source in DirectoryUtils.EnumerateFiles(State.BuildRoot, true))
            {
                string Relative = Path.GetRelativePath(State.BuildRoot, Source);
                string Top = Relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                if (Top.Equals("backups", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (Relative.Replace('\\', '/').StartsWith("PCL/ModpackUpdate/", StringComparison.OrdinalIgnoreCase))
                    continue;
                string Target = Path.Combine(State.ContentRoot, Relative);
                FileUtils.Copy(Source, Target);
                Copied.Add(Target);
            }
            return Copied;
        }

        private static void RollbackApply(UpdateState State, List<string> Moved, IEnumerable<string> Copied)
        {
            foreach (string Target in Copied)
            {
                try
                {
                    if (FileUtils.Exists(Target))
                        FileUtils.Delete(Target);
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, $"回滚删除新文件失败：{Target}");
                }
            }
            foreach (string Name in Moved)
            {
                try
                {
                    string Source = Path.Combine(State.OldRoot, Name);
                    string Target = Path.Combine(State.ContentRoot, Name);
                    if (DirectoryUtils.Exists(Source))
                        DirectoryUtils.Move(Source, Target);
                    else if (FileUtils.Exists(Source))
                        FileUtils.Move(Source, Target);
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, $"回滚移动旧文件失败：{Name}");
                }
            }
            try
            {
                RestoreUserInfo(State);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "回滚恢复用户信息失败");
            }
        }

        #endregion

        #region 未更新清单与完成

        private static void BuildPreserveList(ModMinecraft.McInstance Instance, UpdateState State)
        {
            var BuildFiles = new HashSet<string>(
                DirectoryUtils.EnumerateFiles(State.BuildRoot, true)
                    .Select(f => Path.GetRelativePath(State.BuildRoot, f).Replace('\\', '/')),
                StringComparer.OrdinalIgnoreCase);
            var Entries = new List<PreserveEntry>();
            foreach (string File in DirectoryUtils.EnumerateFiles(State.OldRoot, true))
            {
                string Relative = Path.GetRelativePath(State.OldRoot, File).Replace('\\', '/');
                if (IsPreserveIgnored(Relative))
                    continue;
                if (BuildFiles.Contains(Relative))
                    continue;
                Entries.Add(new PreserveEntry()
                {
                    Path = Relative,
                    Size = new FileInfo(File).Length,
                    State = PreserveState.Pending
                });
            }
            State.Files = Entries.OrderBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToList();
            State.Finished = true;
            SaveState(State);
            Logger.Info($"整合包更新完成，未更新文件 {State.Files.Count} 个");
        }

        private static bool IsPreserveIgnored(string Relative)
        {
            string PathLower = Relative.ToLowerInvariant();
            if (IgnorePreservePrefixes.Any(p => PathLower.StartsWith(p, StringComparison.Ordinal)))
                return true;
            if (!Relative.Contains('/') && IgnorePreserveFiles.Contains(PathLower, StringComparer.OrdinalIgnoreCase))
                return true;
            if (PathLower.EndsWith(".log", StringComparison.Ordinal))
                return true;
            if (PathLower.StartsWith("原始整合包.", StringComparison.Ordinal))
                return true;
            return false;
        }

        private static void FinalizeUpdate(ModMinecraft.McInstance Instance, UpdateCheckResult Check, UpdateState State)
        {
            string Ini = Path.Combine(Instance.PathVersion, @"PCL\Setup.ini");
            ModBase.WriteIni(Ini, "VersionModpackId", Check.Source.ProjectId);
            ModBase.WriteIni(Ini, "VersionModpackVersion", !string.IsNullOrEmpty(Check.Latest.Version) ? Check.Latest.Version : Check.Latest.Display);
            ModBase.WriteIni(Ini, "VersionModpackSource", Check.Source.Platform.ToString());
            ModBase.WriteIni(Ini, "VersionModpackFileId", Check.Latest.Id);
            ModBase.WriteIni(Ini, "VersionModpackUpdateTime", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            ModBase.IniClearCache(Ini);
            Instance.ResetSettingsCache();
            ModBase.WriteIni(ModMinecraft.McFolderSelected + "PCL.ini", "InstanceCache", "");
            SaveState(State);
        }

        #endregion

        #region 状态文件

        private static string GetUpdateRoot(ModMinecraft.McInstance Instance)
        {
            return PathUtils.AddSlashSuffix(Path.Combine(Instance.PathVersion, @"PCL\ModpackUpdate"));
        }

        public static string GetStagingRoot(ModMinecraft.McInstance Instance)
        {
            return GetUpdateRoot(Instance);
        }

        public static UpdateState LoadLatestState(ModMinecraft.McInstance Instance)
        {
            string Root = GetUpdateRoot(Instance);
            if (!DirectoryUtils.Exists(Root))
                return null;
            foreach (string Dir in Directory.GetDirectories(Root).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
            {
                string File = Path.Combine(Dir, "update.json");
                if (!FileUtils.Exists(File))
                    continue;
                try
                {
                    UpdateState State = ParseState(File);
                    if (!PathUtils.IsParentOf(Instance.PathVersion, State.StagingRoot))
                    {
                        Logger.Warn($"忽略临时目录不在实例内的更新记录：{File}");
                        continue;
                    }
                    if (State.Finished)
                        return State;
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, $"读取整合包更新状态失败：{File}");
                }
            }
            return null;
        }

        private static UpdateState ParseState(string File)
        {
            JObject Json = JObject.Parse(FileUtils.ReadAsString(File, Encoding.UTF8));
            var State = new UpdateState()
            {
                InstanceName = (string)Json["InstanceName"] ?? "",
                VersionFolder = (string)Json["VersionFolder"] ?? "",
                ContentRoot = (string)Json["ContentRoot"] ?? "",
                StagingRoot = (string)Json["StagingRoot"] ?? "",
                OldRoot = (string)Json["OldRoot"] ?? "",
                BuildRoot = (string)Json["BuildRoot"] ?? "",
                UserInfoRoot = (string)Json["UserInfoRoot"] ?? "",
                DownloadFile = (string)Json["DownloadFile"] ?? "",
                FromVersion = (string)Json["FromVersion"] ?? "",
                ToVersion = (string)Json["ToVersion"] ?? "",
                Platform = (string)Json["Platform"] ?? "",
                ProjectId = (string)Json["ProjectId"] ?? "",
                VersionId = (string)Json["VersionId"] ?? "",
                CreatedAt = (DateTime?)Json["CreatedAt"] ?? DateTime.MinValue,
                Finished = (bool?)Json["Finished"] ?? false
            };
            foreach (JToken Item in Json["Files"] ?? new JArray())
            {
                State.Files.Add(new PreserveEntry()
                {
                    Path = ((string)Item["Path"] ?? "").Replace('\\', '/'),
                    Size = (long?)Item["Size"] ?? 0L,
                    State = ParsePreserveState((string)Item["State"])
                });
            }
            return State;
        }

        private static PreserveState ParsePreserveState(string Value)
        {
            if (Enum.TryParse(Value, true, out PreserveState State))
                return State;
            return PreserveState.Pending;
        }

        private static void SaveState(UpdateState State)
        {
            if (string.IsNullOrEmpty(State.StagingRoot))
                return;
            DirectoryUtils.Create(State.StagingRoot);
            var Json = new JObject()
            {
                ["SchemaVersion"] = 1,
                ["InstanceName"] = State.InstanceName,
                ["VersionFolder"] = State.VersionFolder,
                ["ContentRoot"] = State.ContentRoot,
                ["StagingRoot"] = State.StagingRoot,
                ["OldRoot"] = State.OldRoot,
                ["BuildRoot"] = State.BuildRoot,
                ["UserInfoRoot"] = State.UserInfoRoot,
                ["DownloadFile"] = State.DownloadFile,
                ["FromVersion"] = State.FromVersion,
                ["ToVersion"] = State.ToVersion,
                ["Platform"] = State.Platform,
                ["ProjectId"] = State.ProjectId,
                ["VersionId"] = State.VersionId,
                ["CreatedAt"] = State.CreatedAt,
                ["Finished"] = State.Finished,
                ["Files"] = new JArray(State.Files.Select(f => new JObject()
                {
                    ["Path"] = f.Path,
                    ["Size"] = f.Size,
                    ["State"] = f.State.ToString()
                }))
            };
            FileUtils.Write(Path.Combine(State.StagingRoot, "update.json"), Json.ToString(), Encoding.UTF8);
        }

        #endregion

        #region 保留文件操作

        /// <summary>把一个未更新文件保留到游戏目录（从 old 临时目录复制）。</summary>
        public static void KeepEntry(UpdateState State, PreserveEntry Entry)
        {
            string Source = ResolveUnder(State.OldRoot, Entry.Path, "临时文件");
            if (!FileUtils.Exists(Source))
                throw new FileNotFoundException("临时目录中找不到该文件，可能已被清理。", Source);
            FileUtils.Copy(Source, ResolveUnder(State.ContentRoot, Entry.Path, "游戏目录文件"));
            Entry.State = PreserveState.Kept;
            SaveState(State);
        }

        /// <summary>不保留该文件：新包有同路径则覆盖，否则从游戏目录删除。</summary>
        public static void DiscardEntry(UpdateState State, PreserveEntry Entry)
        {
            string BuildFile = ResolveUnder(State.BuildRoot, Entry.Path, "新整合包文件");
            string Target = ResolveUnder(State.ContentRoot, Entry.Path, "游戏目录文件");
            if (FileUtils.Exists(BuildFile))
            {
                FileUtils.Copy(BuildFile, Target);
            }
            else if (FileUtils.Exists(Target))
            {
                FileUtils.Delete(Target);
            }
            Entry.State = PreserveState.Discarded;
            SaveState(State);
        }

        /// <summary>把用户选中的文件从 old 临时目录复制回游戏目录，返回复制数量。</summary>
        public static int KeepFiles(UpdateState State, IEnumerable<string> Files)
        {
            int Count = 0;
            foreach (string File in Files)
            {
                if (!FileUtils.Exists(File))
                    continue;
                string Relative = GetRelativeToRoot(State.OldRoot, File);
                if (string.IsNullOrEmpty(Relative))
                    continue; // 只接受临时 old 目录内的文件，避免把任意位置的文件丢进游戏根目录
                string Target = ResolveUnder(State.ContentRoot, Relative, "游戏目录文件");
                FileUtils.Copy(File, Target);
                PreserveEntry Entry = State.Files.FirstOrDefault(f => string.Equals(f.Path, Relative, StringComparison.OrdinalIgnoreCase));
                if (Entry is not null)
                {
                    Entry.State = PreserveState.Kept;
                }
                else
                {
                    State.Files.Add(new PreserveEntry()
                    {
                        Path = Relative,
                        Size = new FileInfo(File).Length,
                        State = PreserveState.Kept
                    });
                }
                Count++;
            }
            if (Count > 0)
                SaveState(State);
            return Count;
        }

        private static string ResolveUnder(string Root, string Relative, string Label)
        {
            string FullPath = Path.GetFullPath(Path.Combine(Root, (Relative ?? "").Replace('/', Path.DirectorySeparatorChar)));
            if (!PathUtils.IsParentOf(Root, FullPath))
                throw new InvalidOperationException($"{Label}路径越界，已阻止操作：{Relative}");
            return FullPath;
        }

        private static string GetRelativeToRoot(string Root, string File)
        {
            string FullRoot = Path.GetFullPath(PathUtils.AddSlashSuffix(Root));
            string FullFile = Path.GetFullPath(File);
            if (!FullFile.StartsWith(FullRoot, StringComparison.OrdinalIgnoreCase))
                return null;
            return Path.GetRelativePath(PathUtils.AddSlashSuffix(Root), File).Replace('\\', '/');
        }

        /// <summary>清理本次更新的临时目录；仍有待处理文件时拒绝。</summary>
        public static void Cleanup(UpdateState State)
        {
            if (State.PendingCount > 0)
                throw new InvalidOperationException($"还有 {State.PendingCount} 个未处理文件，不能清理临时目录。");
            if (string.IsNullOrEmpty(State.StagingRoot) || string.IsNullOrEmpty(State.VersionFolder)
                || !PathUtils.IsParentOf(State.VersionFolder, State.StagingRoot))
                throw new InvalidOperationException("临时目录记录无效，已阻止清理。");
            DirectoryUtils.Delete(State.StagingRoot);
            string Parent = PathUtils.RemoveLastPart(PathUtils.AddSlashSuffix(State.StagingRoot));
            if (!string.IsNullOrEmpty(Parent) && DirectoryUtils.Exists(Parent) && DirectoryUtils.IsEmpty(Parent))
                DirectoryUtils.Delete(Parent);
        }

        #endregion
    }
}
