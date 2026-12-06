using PCL.Download.Servers;

namespace PCL.Download.Tests;

public sealed class ServerCoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pcl-server-tests-" + Guid.NewGuid().ToString("N"));

    public ServerCoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    [Theory]
    [InlineData("1.21.8", 21)]
    [InlineData("1.20.5", 21)]
    [InlineData("1.20.4", 17)]
    [InlineData("1.18", 17)]
    [InlineData("1.17.1", 16)]
    [InlineData("1.16.5", 8)]
    [InlineData("26.1", 25)]
    public void RequiredJavaMajorMatchesMinecraftVersion(string version, int expected)
        => Assert.Equal(expected, ServerCoreCatalog.RequiredJavaMajor(version));

    [Fact]
    public void MapMojangUrlUsesBmclapiForMojangHosts()
    {
        Assert.Equal("https://bmclapi2.bangbang93.com/v2/objects/ab/cdef/server.jar",
            ServerCoreCatalog.MapMojangUrl("https://piston-data.mojang.com/v2/objects/ab/cdef/server.jar"));
        Assert.Equal("https://example.com/server.jar",
            ServerCoreCatalog.MapMojangUrl("https://example.com/server.jar"));
    }

    [Fact]
    public void PropertiesRoundTripPreservesChineseMotd()
    {
        var file = Path.Combine(_root, "server.properties");
        var properties = ServerPropertiesFile.Load(file);
        properties.Set("motd", "你好，服务器");
        properties.Set("server-port", 25566);
        properties.Save();

        var raw = File.ReadAllText(file);
        Assert.Contains("\\u4F60", raw, StringComparison.OrdinalIgnoreCase);
        var reloaded = ServerPropertiesFile.Load(file);
        Assert.Equal("你好，服务器", reloaded.Get("motd"));
        Assert.Equal(25566, reloaded.GetInt("server-port", 0));
    }

    [Fact]
    public void LayoutWritesEulaPropertiesAndScripts()
    {
        var settings = new ServerLaunchSettings
        {
            MemoryMinMb = 1024,
            MemoryMaxMb = 4096,
            Port = 25577,
            Motd = "Test Server",
            LevelName = "test-world"
        };
        var properties = ServerLayout.EnsureServerProperties(_root, settings);
        Assert.Equal(25577, properties.GetInt("server-port", 0));
        Assert.Equal("test-world", properties.Get("level-name"));

        ServerLayout.WriteEula(_root, true);
        Assert.True(ServerLayout.IsEulaAccepted(_root));

        ServerLayout.WriteStartScripts(_root, "server.jar", settings);
        var bat = File.ReadAllText(Path.Combine(_root, "start.bat"));
        Assert.Contains("-Xmx4096M", bat);
        Assert.Contains("server.jar", bat);
        Assert.Contains("nogui", bat);

        var args = ServerLayout.BuildJavaArguments(settings, "server.jar");
        Assert.Contains("-Xms1024M", args);
        Assert.Contains("-Xmx4096M", args);
    }
}
