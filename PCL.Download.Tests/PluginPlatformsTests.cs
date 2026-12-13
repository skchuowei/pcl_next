namespace PCL.Download.Tests;

/// <summary>
/// 插件平台与 Modrinth loaders 的互转测试：插件版本要能被识别成 Plugin，
/// 而带 Fabric/Forge 加载器的版本仍按 Mod 处理。
/// </summary>
public class PluginPlatformsTests
{
    [Theory]
    [InlineData("bukkit", PluginPlatforms.Bukkit)]
    [InlineData("spigot", PluginPlatforms.Spigot)]
    [InlineData("paper", PluginPlatforms.Paper)]
    [InlineData("purpur", PluginPlatforms.Purpur)]
    [InlineData("folia", PluginPlatforms.Folia)]
    [InlineData("sponge", PluginPlatforms.Sponge)]
    [InlineData("bungeecord", PluginPlatforms.BungeeCord)]
    [InlineData("waterfall", PluginPlatforms.Waterfall)]
    [InlineData("velocity", PluginPlatforms.Velocity)]
    [InlineData("PAPER", PluginPlatforms.Paper)]
    [InlineData("fabric", PluginPlatforms.None)]
    [InlineData("", PluginPlatforms.None)]
    public void FromModrinthLoader_单值映射(string loader, PluginPlatforms expected)
        => Assert.Equal(expected, PluginPlatformsExtensions.FromModrinthLoader(loader));

    [Fact]
    public void FromModrinthLoaders_聚合位()
    {
        Assert.Equal(PluginPlatforms.Bukkit | PluginPlatforms.Spigot | PluginPlatforms.Paper | PluginPlatforms.Folia,
            PluginPlatformsExtensions.FromModrinthLoaders(["bukkit", "folia", "paper", "spigot"]));
        Assert.Equal(PluginPlatforms.None, PluginPlatformsExtensions.FromModrinthLoaders(["fabric", "forge"]));
        Assert.Equal(PluginPlatforms.None, PluginPlatformsExtensions.FromModrinthLoaders(null));
    }

    [Fact]
    public void ToModrinthCategory_与反推映射一致()
    {
        foreach (var platform in PluginPlatformsExtensions.SinglePlatforms)
        {
            var category = platform.ToModrinthCategory();
            Assert.NotNull(category);
            Assert.Equal(platform, PluginPlatformsExtensions.FromModrinthLoader(category));
        }
    }
}