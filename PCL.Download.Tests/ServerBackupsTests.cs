using PCL.Download.Servers;

namespace PCL.Download.Tests;

/// <summary>世界备份：打包、列举、还原（含还原前安全备份）与删除。临时目录用后即删。</summary>
public class ServerBackupsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pcl-server-backup-" + Guid.NewGuid().ToString("n"));

    public ServerBackupsTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "server", "world", "region"));
        File.WriteAllText(Path.Combine(_root, "server", "world", "level.dat"), "original");
        File.WriteAllText(Path.Combine(_root, "server", "world", "region", "r.0.0.mca"), "region-data");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (Exception) { /* 临时目录清理失败不影响断言 */ }
    }

    private string ServerPath => Path.Combine(_root, "server");
    private string WorldPath => Path.Combine(ServerPath, "world");

    [Fact]
    public void List_备份目录不存在时返回空()
    {
        var emptyServer = Path.Combine(_root, "no-such-server");
        Assert.Empty(ServerBackups.List(emptyServer));
    }

    [Fact]
    public async Task CreateAsync_生成zip并可列举()
    {
        var zip = await ServerBackups.CreateAsync(WorldPath, ServerPath);
        Assert.True(File.Exists(zip));
        Assert.StartsWith(ServerBackups.GetFolder(ServerPath), zip);
        Assert.Equal("world-", Path.GetFileName(zip)[..6]);
        var list = ServerBackups.List(ServerPath);
        var entry = Assert.Single(list);
        Assert.Equal(Path.GetFileName(zip), entry.FileName);
        Assert.True(entry.Size > 0);
    }

    [Fact]
    public async Task CreateAsync_目录不存在时抛异常()
    {
        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            ServerBackups.CreateAsync(Path.Combine(_root, "missing"), ServerPath));
    }

    [Fact]
    public async Task RestoreAsync_覆盖世界并保留还原前安全备份()
    {
        var zip = await ServerBackups.CreateAsync(WorldPath, ServerPath, "keep");

        // 破坏世界：改内容、加多余文件
        File.WriteAllText(Path.Combine(WorldPath, "level.dat"), "broken");
        File.WriteAllText(Path.Combine(WorldPath, "junk.txt"), "junk");

        var safety = await ServerBackups.RestoreAsync(ServerPath, WorldPath, zip);

        Assert.Equal("original", File.ReadAllText(Path.Combine(WorldPath, "level.dat")));
        Assert.Equal("region-data", File.ReadAllText(Path.Combine(WorldPath, "region", "r.0.0.mca")));
        Assert.False(File.Exists(Path.Combine(WorldPath, "junk.txt")));
        Assert.NotNull(safety);
        Assert.True(File.Exists(safety!));
        Assert.Contains(ServerBackups.BeforeRestoreLabel, Path.GetFileName(safety));
        Assert.Equal(2, ServerBackups.List(ServerPath).Count);
    }

    [Fact]
    public async Task RestoreAsync_世界目录不存在时不产生安全备份()
    {
        var zip = await ServerBackups.CreateAsync(WorldPath, ServerPath);
        Directory.Delete(WorldPath, true);

        var safety = await ServerBackups.RestoreAsync(ServerPath, WorldPath, zip);

        Assert.Null(safety);
        Assert.True(File.Exists(Path.Combine(WorldPath, "level.dat")));
    }

    [Fact]
    public async Task RestoreAsync_备份文件缺失时抛异常且不动世界()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() =>
            ServerBackups.RestoreAsync(ServerPath, WorldPath, Path.Combine(_root, "nope.zip")));
        Assert.Equal("original", File.ReadAllText(Path.Combine(WorldPath, "level.dat")));
    }

    [Fact]
    public async Task Delete_移除备份且忽略已删除文件()
    {
        var zip = await ServerBackups.CreateAsync(WorldPath, ServerPath);
        ServerBackups.Delete(zip);
        Assert.False(File.Exists(zip));
        Assert.Empty(ServerBackups.List(ServerPath));
        ServerBackups.Delete(zip); // 再删一次不抛异常
    }
}