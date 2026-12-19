using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using PCL.Download.Worlds;
using Xunit;

namespace PCL.Download.Tests;

public class WorldBackupTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pcl-world-backup-" + Guid.NewGuid().ToString("n"));
    private readonly string _world;
    private readonly string _backups;

    public WorldBackupTests()
    {
        Directory.CreateDirectory(_root);
        _world = Path.Combine(_root, "saves", "MyWorld");
        _backups = Path.Combine(_root, "version", "backups", "worlds", "MyWorld");
        Directory.CreateDirectory(_world);
        Directory.CreateDirectory(_backups);
        File.WriteAllText(Path.Combine(_world, "level.dat"), "LEVEL");
        Directory.CreateDirectory(Path.Combine(_world, "region"));
        File.WriteAllBytes(Path.Combine(_world, "region", "r.0.0.mca"), new byte[] { 1, 2, 3, 4 });
        Directory.CreateDirectory(Path.Combine(_world, "data"));
        File.WriteAllText(Path.Combine(_world, "data", "map.dat"), "MAP");
        File.WriteAllText(Path.Combine(_world, "session.lock"), "LOCK");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
        catch (Exception) { }
    }

    [Fact]
    public void 备份跳过sessionlock_还原恢复文件并自动生成兜底备份()
    {
        var backup = WorldBackupService.CreateBackup(_world, _backups);
        Assert.True(File.Exists(backup.FilePath));
        Assert.False(backup.IsPreRestore);
        Assert.Equal(3, backup.EntryCount);

        using (var archive = ZipFile.OpenRead(backup.FilePath))
        {
            var names = archive.Entries.Select(e => e.FullName).ToList();
            Assert.Contains("level.dat", names);
            Assert.Contains("region/r.0.0.mca", names);
            Assert.Contains("data/map.dat", names);
            Assert.DoesNotContain(names, n => n.EndsWith("session.lock", StringComparison.OrdinalIgnoreCase));
        }

        // 改动原存档：改文件、删文件、加文件
        File.WriteAllText(Path.Combine(_world, "level.dat"), "CHANGED");
        File.Delete(Path.Combine(_world, "region", "r.0.0.mca"));
        File.WriteAllText(Path.Combine(_world, "extra.txt"), "EXTRA");

        var result = WorldBackupService.RestoreBackup(backup.FilePath, _world, _backups);
        Assert.Equal("LEVEL", File.ReadAllText(Path.Combine(_world, "level.dat")));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(Path.Combine(_world, "region", "r.0.0.mca")));
        Assert.False(File.Exists(Path.Combine(_world, "extra.txt")));
        Assert.NotNull(result.PreRestoreBackup);
        Assert.True(File.Exists(result.PreRestoreBackup!.FilePath));
        Assert.True(result.PreRestoreBackup.IsPreRestore);

        var list = WorldBackupService.ListBackups(_backups);
        Assert.Equal(2, list.Count);
        Assert.Contains(list, i => i.IsPreRestore);
        Assert.Contains(list, i => !i.IsPreRestore && i.EntryCount == 3);
    }

    [Fact]
    public void 损坏的备份列出时标记为不可读()
    {
        var path = Path.Combine(_backups, "backup-broken.zip");
        File.WriteAllText(path, "not a zip");
        var list = WorldBackupService.ListBackups(_backups);
        var item = Assert.Single(list);
        Assert.Equal(-1, item.EntryCount);
    }

    [Fact]
    public void 包含越界路径的备份拒绝还原()
    {
        var path = Path.Combine(_backups, "evil.zip");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("../outside.txt");
            using var writer = new StreamWriter(entry.Open());
            writer.Write("bad");
        }
        Assert.Throws<InvalidDataException>(() =>
            WorldBackupService.RestoreBackup(path, _world, _backups, makePreRestoreBackup: false));
    }

    [Fact]
    public void 存档被占用时拒绝备份()
    {
        using var lockFile = new FileStream(Path.Combine(_world, "session.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Throws<InvalidOperationException>(() => WorldBackupService.CreateBackup(_world, _backups));
    }

    [Fact]
    public void 备份目录按实例与存档名生成()
    {
        var path = WorldBackupService.GetBackupDirectory(@"C:\inst\versions\测试", "存档:1");
        Assert.Contains(Path.Combine("backups", "worlds"), path);
        Assert.EndsWith("存档_1", path);
    }
}