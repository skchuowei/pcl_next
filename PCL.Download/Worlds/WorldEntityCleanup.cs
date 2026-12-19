using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using PCL.Download.Worlds.Nbt;

namespace PCL.Download.Worlds;

/// <summary>实体清理进度。</summary>
public sealed class WorldCleanupProgress
{
    public string Stage { get; init; } = "";
    public int Done { get; init; }
    public int Total { get; init; }
    public double Percent => Total > 0 ? Math.Min(100d, Done * 100d / Total) : 0d;
}

/// <summary>存档实体扫描结果：按实体 ID 统计数量。</summary>
public sealed class WorldEntityScanResult
{
    public Dictionary<string, int> Counts { get; } = new(StringComparer.Ordinal);
    public int Total => Counts.Values.Sum();
    public int EntityChunks { get; set; }
    public List<string> Warnings { get; } = [];
}

/// <summary>实体清理结果。</summary>
public sealed class WorldEntityCleanupReport
{
    public Dictionary<string, int> Removed { get; } = new(StringComparer.Ordinal);
    public int RemovedTotal => Removed.Values.Sum();
    public int KeptNamed { get; set; }
    public int ModifiedChunks { get; set; }
    public int SavedRegions { get; set; }
    public List<string> Warnings { get; } = [];
}

/// <summary>
/// 离线扫描并清理 Java 版存档中的实体（含掉落的物品实体）。
/// 1.17+ 读取 <c>entities/*.mca</c> 的 <c>Entities</c> 列表；旧版本读取 <c>region/*.mca</c> 内嵌的
/// <c>Level.Entities</c>。玩家实体永远不会被清理。
/// </summary>
public static class WorldEntityCleanup
{
    public const string PlayerEntityId = "minecraft:player";

    /// <summary>扫描存档中的全部实体并按 ID 计数。</summary>
    public static WorldEntityScanResult Scan(
        string worldDirectory,
        CancellationToken cancellationToken = default,
        IProgress<WorldCleanupProgress>? progress = null)
    {
        var result = new WorldEntityScanResult();
        if (!ValidateWorld(worldDirectory, result.Warnings))
            return result;

        var files = EnumerateEntityRegionFiles(worldDirectory);
        var done = 0;
        progress?.Report(new WorldCleanupProgress { Stage = "正在扫描实体", Done = 0, Total = files.Count });
        foreach (var regionPath in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var region = RegionFile.Open(regionPath);
                var unreadable = 0;
                foreach (var (x, z) in region.EnumerateChunks())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var chunk = region.ReadChunk(x, z);
                    if (chunk is null)
                    {
                        unreadable++;
                        continue;
                    }
                    var chunkHasEntity = false;
                    foreach (var list in GetEntityLists(chunk))
                    {
                        foreach (var entity in list.Items.OfType<NbtCompound>())
                        {
                            var id = GetEntityId(entity);
                            if (id.Length == 0) continue;
                            result.Counts[id] = result.Counts.TryGetValue(id, out var count) ? count + 1 : 1;
                            chunkHasEntity = true;
                        }
                    }
                    if (chunkHasEntity)
                        result.EntityChunks++;
                }
                if (unreadable > 0)
                    result.Warnings.Add($"{Path.GetFileName(regionPath)}：有 {unreadable} 个区块无法解析（可能为 LZ4 压缩或数据损坏），已跳过。");
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"{Path.GetFileName(regionPath)}：{ex.Message}");
            }
            done++;
            progress?.Report(new WorldCleanupProgress { Stage = "正在扫描实体", Done = done, Total = files.Count });
        }
        return result;
    }

    /// <summary>
    /// 按实体 ID 清理实体。<paramref name="keepNamed"/> 为 true 时，带 CustomName 的实体会被保留。
    /// </summary>
    public static WorldEntityCleanupReport Clean(
        string worldDirectory,
        IReadOnlyCollection<string> entityIds,
        bool keepNamed = true,
        CancellationToken cancellationToken = default,
        IProgress<WorldCleanupProgress>? progress = null)
    {
        var result = new WorldEntityCleanupReport();
        if (!ValidateWorld(worldDirectory, result.Warnings))
            return result;

        var selected = new HashSet<string>(entityIds ?? [], StringComparer.Ordinal);
        if (selected.Remove(PlayerEntityId))
            result.Warnings.Add("玩家实体不会被清理，已自动忽略 minecraft:player。");
        if (selected.Count == 0)
            return result;

        var files = EnumerateEntityRegionFiles(worldDirectory);
        var done = 0;
        progress?.Report(new WorldCleanupProgress { Stage = "正在清理实体", Done = 0, Total = files.Count });
        foreach (var regionPath in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var region = RegionFile.Open(regionPath);
                var regionDirty = false;
                foreach (var (x, z) in region.EnumerateChunks())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var chunk = region.ReadChunk(x, z);
                    if (chunk is null) continue;

                    var chunkModified = false;
                    foreach (var list in GetEntityLists(chunk))
                    {
                        for (var i = list.Items.Count - 1; i >= 0; i--)
                        {
                            if (list.Items[i] is not NbtCompound entity) continue;
                            var id = GetEntityId(entity);
                            if (id.Length == 0 || id == PlayerEntityId || !selected.Contains(id)) continue;
                            if (keepNamed && HasCustomName(entity))
                            {
                                result.KeptNamed++;
                                continue;
                            }
                            list.Items.RemoveAt(i);
                            result.Removed[id] = result.Removed.TryGetValue(id, out var count) ? count + 1 : 1;
                            chunkModified = true;
                        }
                    }
                    if (!chunkModified) continue;
                    region.SetChunk(x, z, chunk);
                    result.ModifiedChunks++;
                    regionDirty = true;
                }
                if (regionDirty)
                {
                    region.Save();
                    result.SavedRegions++;
                }
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"{Path.GetFileName(regionPath)}：{ex.Message}");
            }
            done++;
            progress?.Report(new WorldCleanupProgress { Stage = "正在清理实体", Done = done, Total = files.Count });
        }
        return result;
    }

    /// <summary>把实体 ID 转成更容易识别的显示名（未收录的保留原 ID）。</summary>
    public static string GetFriendlyName(string entityId) => entityId switch
    {
        "minecraft:item" => "掉落物",
        "minecraft:experience_orb" => "经验球",
        "minecraft:arrow" => "箭",
        "minecraft:spectral_arrow" => "光灵箭",
        "minecraft:trident" => "三叉戟",
        "minecraft:zombie" => "僵尸",
        "minecraft:skeleton" => "骷髅",
        "minecraft:creeper" => "苦力怕",
        "minecraft:spider" => "蜘蛛",
        "minecraft:enderman" => "末影人",
        "minecraft:slime" => "史莱姆",
        "minecraft:witch" => "女巫",
        "minecraft:villager" => "村民",
        "minecraft:iron_golem" => "铁傀儡",
        "minecraft:sheep" => "羊",
        "minecraft:cow" => "牛",
        "minecraft:pig" => "猪",
        "minecraft:chicken" => "鸡",
        "minecraft:horse" => "马",
        "minecraft:wolf" => "狼",
        "minecraft:cat" => "猫",
        "minecraft:armor_stand" => "盔甲架",
        "minecraft:item_frame" => "物品展示框",
        "minecraft:glow_item_frame" => "荧光物品展示框",
        "minecraft:painting" => "画",
        "minecraft:minecart" => "矿车",
        "minecraft:boat" => "船",
        "minecraft:tnt" => "点燃的 TNT",
        "minecraft:falling_block" => "下落的方块",
        "minecraft:area_effect_cloud" => "药水效果云",
        "minecraft:firework_rocket" => "烟花火箭",
        _ => entityId
    };

    private static bool ValidateWorld(string worldDirectory, List<string> warnings)
    {
        return WorldTextScanner.ValidateWorld(worldDirectory, warnings);
    }

    private static List<string> EnumerateEntityRegionFiles(string worldDirectory)
    {
        var files = new List<string>();
        if (string.IsNullOrWhiteSpace(worldDirectory) || !Directory.Exists(worldDirectory))
            return files;
        // 1.17+ 实体独立存放在 entities/；存在该目录时不再扫描 region/，避免把现代存档的全部区块
        // 解压一遍才发现里面没有实体（与旧版 Level.Entities 的存放位置互斥）。
        var entitiesDir = Path.Combine(worldDirectory, "entities");
        var folder = Directory.Exists(entitiesDir) ? entitiesDir : Path.Combine(worldDirectory, "region");
        if (Directory.Exists(folder))
            files.AddRange(Directory.EnumerateFiles(folder, "*.mca"));
        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    private static IEnumerable<NbtList> GetEntityLists(NbtCompound chunk)
    {
        var seen = new HashSet<NbtList>();
        foreach (var key in new[] { "Entities", "entities" })
        {
            if (chunk.Get(key) is NbtList rootList && seen.Add(rootList))
                yield return rootList;
            if (chunk.Get("Level") is NbtCompound level && level.Get(key) is NbtList levelList && seen.Add(levelList))
                yield return levelList;
        }
    }

    private static string GetEntityId(NbtCompound entity)
        => (entity.GetString("id") ?? "").Trim();

    private static bool HasCustomName(NbtCompound entity)
        => entity.Get("CustomName") is NbtString { Value.Length: > 0 };
}