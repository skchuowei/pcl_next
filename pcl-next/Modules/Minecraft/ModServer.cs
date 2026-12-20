using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using MeloongCore;
using MeloongCore.Extensions;
using PCL.Download.Servers;

namespace PCL
{
    /// <summary>
    /// 一个被 PCL 管理的 Minecraft 服务器实例。数据真源是服务器目录下的 .pcl-server.json。
    /// </summary>
    public sealed class ModServer
    {
        public const string MetadataFileName = ".pcl-server.json";

        public string Path { get; }
        public ModServerMetadata Metadata { get; }

        public ModServer(string path, ModServerMetadata metadata)
        {
            Path = PathUtils.AddSlashSuffix(path);
            Metadata = metadata;
            if (string.IsNullOrWhiteSpace(Metadata.Name))
                Metadata.Name = PathUtils.GetLastPart(Path);
        }

        public string Name => Metadata.Name;
        public string JarPath => Path + Metadata.Jar;
        public bool IsRunning => ModServerRuntime.IsRunning(this);

        public string CoreDisplay => Metadata.CoreKind switch
        {
            ServerCoreKind.Vanilla => $"原版 {Metadata.MinecraftVersion}",
            ServerCoreKind.Paper => $"Paper {Metadata.MinecraftVersion}" + (string.IsNullOrEmpty(Metadata.Build) ? "" : $" #{Metadata.Build}"),
            ServerCoreKind.Purpur => $"Purpur {Metadata.MinecraftVersion}" + (string.IsNullOrEmpty(Metadata.Build) ? "" : $" #{Metadata.Build}"),
            ServerCoreKind.Folia => $"Folia {Metadata.MinecraftVersion}" + (string.IsNullOrEmpty(Metadata.Build) ? "" : $" #{Metadata.Build}"),
            ServerCoreKind.Fabric => $"Fabric {Metadata.MinecraftVersion}" + (string.IsNullOrEmpty(Metadata.LoaderVersion) ? "" : $" / {Metadata.LoaderVersion}"),
            ServerCoreKind.Forge => $"Forge {Metadata.MinecraftVersion}" + (string.IsNullOrEmpty(Metadata.LoaderVersion) ? "" : $" / {Metadata.LoaderVersion}"),
            ServerCoreKind.NeoForge => $"NeoForge {Metadata.MinecraftVersion}" + (string.IsNullOrEmpty(Metadata.LoaderVersion) ? "" : $" / {Metadata.LoaderVersion}"),
            _ => Metadata.CoreKind.ToString()
        };

        public string Info
        {
            get
            {
                var plugins = PluginCount;
                return $"{CoreDisplay} · 端口 {Port}" + (plugins > 0 ? $" · {plugins} 个插件" : "");
            }
        }

        public int Port
        {
            get
            {
                try
                {
                    var properties = ServerPropertiesFile.Load(Path + ServerLayout.PropertiesFileName);
                    return properties.GetInt("server-port", Metadata.Port);
                }
                catch
                {
                    return Metadata.Port;
                }
            }
        }

        public string WorldName
        {
            get
            {
                try
                {
                    return ServerPropertiesFile.Load(Path + ServerLayout.PropertiesFileName)
                        .Get("level-name") ?? "world";
                }
                catch
                {
                    return "world";
                }
            }
        }

        public string WorldPath => ServerLayout.GetWorldDirectory(Path, WorldName);

        public int PluginCount
        {
            get
            {
                try
                {
                    var folder = Path + @"plugins\";
                    return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "*.jar").Count() : 0;
                }
                catch
                {
                    return 0;
                }
            }
        }

        public string LogoPath
        {
            get
            {
                var icon = Path + "server-icon.png";
                return File.Exists(icon) ? icon : ModBase.PathImage + "Blocks/CommandBlock.png";
            }
        }

        public ModServerMetadata Save()
        {
            ModServerMetadata.Save(Path, Metadata);
            return Metadata;
        }

        public void Rename(string newName)
        {
            Metadata.Name = newName.Trim();
            Save();
        }

        public static ModServer? Load(string path)
        {
            if (!Directory.Exists(path)) return null;
            var metadata = ModServerMetadata.Load(path);
            return metadata is null ? null : new ModServer(path, metadata);
        }
    }

    /// <summary>
    /// .pcl-server.json 的持久化模型。字段只增不改；读取失败时返回 null，由调用方决定是否重新导入。
    /// </summary>
    public sealed class ModServerMetadata
    {
        public int Schema { get; set; } = 1;
        public string Name { get; set; } = "";
        public ServerCoreKind CoreKind { get; set; } = ServerCoreKind.Vanilla;
        public string MinecraftVersion { get; set; } = "";
        public string? LoaderVersion { get; set; }
        public string? Build { get; set; }
        public string Jar { get; set; } = ServerLayout.DefaultJarName;
        public string? JavaPath { get; set; }
        public int JavaMajor { get; set; }
        public int MemoryMinMb { get; set; } = 1024;
        public int MemoryMaxMb { get; set; } = 4096;
        public int Port { get; set; } = 25565;
        public bool Initialized { get; set; }
        public bool EulaAccepted { get; set; }
        public DateTimeOffset? EulaAcceptedAt { get; set; }
        public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
        public DateTimeOffset? LastStartedAt { get; set; }
        public DateTimeOffset? LastStoppedAt { get; set; }
        public long TotalRuntimeSeconds { get; set; }
        public int LaunchCount { get; set; }
        // 自动任务（P3）：只增字段不改旧字段；时间均为上次成功/触发时间，用于推算下一次。
        public bool AutoBackupEnabled { get; set; }
        public int AutoBackupIntervalMinutes { get; set; } = 60;
        public DateTimeOffset? LastAutoBackupAt { get; set; }
        public bool AutoRestartEnabled { get; set; }
        public int AutoRestartIntervalMinutes { get; set; } = 360;
        public DateTimeOffset? LastAutoRestartAt { get; set; }

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };

        public static ModServerMetadata? Load(string serverDirectory)
        {
            var file = System.IO.Path.Combine(serverDirectory, ModServer.MetadataFileName);
            if (!File.Exists(file)) return null;
            try
            {
                return JsonSerializer.Deserialize<ModServerMetadata>(File.ReadAllText(file), JsonOptions);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, $"读取服务器元数据失败：{file}");
                return null;
            }
        }

        public static void Save(string serverDirectory, ModServerMetadata metadata)
        {
            Directory.CreateDirectory(serverDirectory);
            var file = System.IO.Path.Combine(serverDirectory, ModServer.MetadataFileName);
            File.WriteAllText(file, JsonSerializer.Serialize(metadata, JsonOptions));
        }
    }

    /// <summary>
    /// 服务器根目录：用户第一次下载服务端时选择，之后只登记在设置里，不写入 LaunchFolders。
    /// </summary>
    public sealed class ModServerRoot
    {
        public string Name { get; }
        public string Path { get; }

        public ModServerRoot(string name, string path)
        {
            Name = name;
            Path = PathUtils.AddSlashSuffix(path);
        }

        public override string ToString() => $"{Name}：{Path}";
    }

    /// <summary>
    /// 服务器根目录与当前选中服务器的注册表。
    /// </summary>
    public static class ModServerRegistry
    {
        private const string SettingKey = "ServerRoots";
        private static List<ModServerRoot>? _roots;

        /// <summary>根列表变化时递增，供页面判断是否需要重建左侧列表。</summary>
        public static int Version { get; private set; }

        public static event Action? RootsChanged;
        public static event Action? SelectionChanged;

        public static IReadOnlyList<ModServerRoot> GetRoots()
        {
            if (_roots is not null) return _roots;
            _roots = new List<ModServerRoot>();
            var raw = Settings.Get<string>(SettingKey);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                foreach (var entry in raw.Split('|'))
                {
                    var parts = entry.Split('>');
                    if (parts.Length < 2 || string.IsNullOrWhiteSpace(parts[1])) continue;
                    _roots.Add(new ModServerRoot(parts[0], parts[1]));
                }
            }
            return _roots;
        }

        public static void Refresh()
        {
            _roots = null;
            Version++;
            RootsChanged?.Invoke();
        }

        public static ModServerRoot AddRoot(string name, string path)
        {
            path = PathUtils.AddSlashSuffix(path);
            if (string.IsNullOrWhiteSpace(name)) name = PathUtils.GetLastPart(path);
            if (name.Contains('>') || name.Contains('|'))
                throw new ArgumentException("服务器目录名称不能包含 > 或 |");
            var roots = GetRoots().ToList();
            var existing = roots.FirstOrDefault(r => PathUtils.IsSame(r.Path, path));
            if (existing is not null)
                roots.Remove(existing);
            var root = new ModServerRoot(name.Trim(), path);
            roots.Add(root);
            Save(roots);
            return root;
        }

        public static void RemoveRoot(string path)
        {
            var roots = GetRoots().Where(r => !PathUtils.IsSame(r.Path, path)).ToList();
            Save(roots);
            if (BrowsingRoot is not null && PathUtils.IsSame(BrowsingRoot.Path, path))
            {
                BrowsingRoot = null;
                Selected = null;
                IsManaging = false;
            }
        }

        public static void RenameRoot(string path, string newName)
        {
            var roots = GetRoots().ToList();
            var index = roots.FindIndex(r => PathUtils.IsSame(r.Path, path));
            if (index < 0) return;
            roots[index] = new ModServerRoot(newName.Trim(), roots[index].Path);
            Save(roots);
        }

        private static void Save(IEnumerable<ModServerRoot> roots)
        {
            Settings.Set(SettingKey, roots.Select(r => $"{r.Name}>{r.Path}").Join("|"));
            Refresh();
        }

        public static IReadOnlyList<ModServer> ScanServers(ModServerRoot root)
        {
            var result = new List<ModServer>();
            try
            {
                if (!Directory.Exists(root.Path)) return result;
                foreach (var directory in Directory.EnumerateDirectories(root.Path))
                {
                    var server = ModServer.Load(directory);
                    if (server is not null) result.Add(server);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, $"扫描服务器目录失败：{root.Path}");
            }
            return result.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        /// <summary>当前在左侧选中的服务器根；为 null 表示右侧显示游戏版本列表。</summary>
        public static ModServerRoot? BrowsingRoot { get; set; }

        /// <summary>当前选中的服务器；点击服务器卡片后进入服务器管理模式。</summary>
        public static ModServer? Selected { get; set; }

        /// <summary>是否处于服务器管理页（启动页右栏切换的依据）。</summary>
        public static bool IsManaging { get; set; }

        public static void Select(ModServer server)
        {
            Selected = server;
            IsManaging = true;
            SelectionChanged?.Invoke();
        }

        public static void ExitManagement()
        {
            IsManaging = false;
            Selected = null;
            SelectionChanged?.Invoke();
        }
    }
}
