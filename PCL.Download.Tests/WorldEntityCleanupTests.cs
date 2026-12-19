using System;
using System.IO;
using PCL.Download.Worlds;
using PCL.Download.Worlds.Nbt;
using Xunit;

namespace PCL.Download.Tests;

public class WorldEntityCleanupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pcl-world-cleanup-" + Guid.NewGuid().ToString("n"));
    private readonly string _world;

    public WorldEntityCleanupTests()
    {
        Directory.CreateDirectory(_root);
        _world = Path.Combine(_root, "World");
        Directory.CreateDirectory(_world);
        File.WriteAllBytes(Path.Combine(_world, "level.dat"), new byte[] { 1 });
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
        catch (Exception) { }
    }

    [Fact]
    public void 扫描并清理现代entities区域_保留命名实体与玩家()
    {
        var dir = Path.Combine(_world, "entities");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "r.0.0.mca");
        File.WriteAllBytes(path, new byte[8192]);
        using (var region = RegionFile.Open(path))
        {
            region.SetChunk(0, 0, BuildChunk("Entities",
                ("minecraft:item", null),
                ("minecraft:item", null),
                ("minecraft:zombie", "Bob"),
                ("minecraft:zombie", null),
                ("minecraft:player", null),
                ("minecraft:armor_stand", null)));
            region.SetChunk(1, 0, BuildChunk("Entities", ("minecraft:item", null)));
            region.Save();
        }

        var scan = WorldEntityCleanup.Scan(_world);
        Assert.Empty(scan.Warnings);
        Assert.Equal(3, scan.Counts["minecraft:item"]);
        Assert.Equal(2, scan.Counts["minecraft:zombie"]);
        Assert.Equal(1, scan.Counts["minecraft:player"]);
        Assert.Equal(1, scan.Counts["minecraft:armor_stand"]);
        Assert.Equal(7, scan.Total);
        Assert.Equal(2, scan.EntityChunks);

        var report = WorldEntityCleanup.Clean(_world, new[] { "minecraft:item", "minecraft:zombie", "minecraft:player" }, keepNamed: true);
        Assert.Contains(report.Warnings, w => w.Contains("player", StringComparison.Ordinal));
        Assert.Equal(3, report.Removed["minecraft:item"]);
        Assert.Equal(1, report.Removed["minecraft:zombie"]);
        Assert.Equal(1, report.KeptNamed);
        Assert.Equal(2, report.ModifiedChunks);
        Assert.Equal(1, report.SavedRegions);
        Assert.Equal(4, report.RemovedTotal);

        var after = WorldEntityCleanup.Scan(_world);
        Assert.False(after.Counts.ContainsKey("minecraft:item"));
        Assert.Equal(1, after.Counts["minecraft:zombie"]);
        Assert.Equal(1, after.Counts["minecraft:player"]);
        Assert.Equal(1, after.Counts["minecraft:armor_stand"]);
    }

    [Fact]
    public void 旧版region内嵌实体也能扫描与清理()
    {
        var dir = Path.Combine(_world, "region");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "r.0.0.mca");
        File.WriteAllBytes(path, new byte[8192]);
        var root = new NbtCompound();
        var level = new NbtCompound();
        var entities = new NbtList(NbtIO.TagCompound);
        entities.Items.Add(new NbtCompound { }.WithId("minecraft:item"));
        entities.Items.Add(new NbtCompound { }.WithId("minecraft:item"));
        entities.Items.Add(new NbtCompound { }.WithId("minecraft:pig"));
        level.Set("Entities", entities);
        root.Set("Level", level);
        using (var region = RegionFile.Open(path))
        {
            region.SetChunk(0, 0, root);
            region.Save();
        }

        var scan = WorldEntityCleanup.Scan(_world);
        Assert.Equal(2, scan.Counts["minecraft:item"]);
        Assert.Equal(1, scan.Counts["minecraft:pig"]);

        var report = WorldEntityCleanup.Clean(_world, new[] { "minecraft:item" });
        Assert.Equal(2, report.RemovedTotal);
        var after = WorldEntityCleanup.Scan(_world);
        Assert.False(after.Counts.ContainsKey("minecraft:item"));
        Assert.Equal(1, after.Counts["minecraft:pig"]);
    }

    [Fact]
    public void 未选类型保持不变_空选择不修改文件()
    {
        var dir = Path.Combine(_world, "entities");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "r.0.0.mca");
        File.WriteAllBytes(path, new byte[8192]);
        using (var region = RegionFile.Open(path))
        {
            region.SetChunk(0, 0, BuildChunk("Entities", ("minecraft:item", null)));
            region.Save();
        }
        var before = File.ReadAllBytes(path);

        var report = WorldEntityCleanup.Clean(_world, Array.Empty<string>());
        Assert.Equal(0, report.RemovedTotal);
        Assert.Equal(before, File.ReadAllBytes(path));
    }

    private static NbtCompound BuildChunk(string key, params (string Id, string? Name)[] entities)
    {
        var root = new NbtCompound();
        root.Set("DataVersion", new NbtInt(3953));
        var list = new NbtList(NbtIO.TagCompound);
        foreach (var (id, name) in entities)
        {
            var entity = new NbtCompound();
            entity.Set("id", new NbtString(id));
            if (!string.IsNullOrEmpty(name))
                entity.Set("CustomName", new NbtString("{\"text\":\"" + name + "\"}"));
            list.Items.Add(entity);
        }
        root.Set(key, list);
        return root;
    }
}

internal static class NbtTestExtensions
{
    public static NbtCompound WithId(this NbtCompound compound, string id)
    {
        compound.Set("id", new NbtString(id));
        return compound;
    }
}