namespace PCL.Download.Tests;

/// <summary>
/// 资源搜索版本筛选框的输入清洗与校验。
/// 回归点：手输 "1,.18.2" 曾原样拼进 Modrinth facet → 0 命中 → 页面只显示「没有搜索结果」。
/// </summary>
public class GameVersionFilterTests
{
    [Theory]
    [InlineData("1.18.2", "1.18.2")]
    [InlineData(" 1.18.2 ", "1.18.2")]
    [InlineData("1,.18.2", "1.18.2")]      // 小数点误打成逗号（本次事故输入）
    [InlineData("1..18.2", "1.18.2")]      // 重复小数点
    [InlineData("1。18。2", "1.18.2")]      // 全角句号
    [InlineData("１．１８．２", "1.18.2")]     // 全角数字与小数点（NFKC）
    [InlineData("1，18.2", "1.18.2")]      // 全角逗号
    [InlineData("1.18.2.", "1.18.2")]      // 尾部多余的点
    [InlineData("24w14a", "24w14a")]
    [InlineData("1.21.5-pre1", "1.21.5-pre1")]
    public void Normalize_纠正常见手输错误(string raw, string expected)
    {
        Assert.Equal(expected, GameVersionFilter.Normalize(raw));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("...")]
    public void Normalize_空白或纯标点返回null表示不筛选(string? raw)
    {
        Assert.Null(GameVersionFilter.Normalize(raw));
    }

    [Theory]
    [InlineData("1.18.2")]
    [InlineData("1.20")]
    [InlineData("26.2")]
    [InlineData("24w14a")]
    [InlineData("12w01a")]
    [InlineData("1.21.5-pre1")]
    [InlineData("1.21.5-rc1")]
    [InlineData("a1.2.6")]
    [InlineData("b1.7.3")]
    public void IsValid_合法版本号(string version)
    {
        Assert.True(GameVersionFilter.IsValid(version));
    }

    [Theory]
    [InlineData("1,.18.2")] // 未经 Normalize 的原样脏输入
    [InlineData("全部 (也可自行输入)")]
    [InlineData("abc")]
    [InlineData("1.18.2*")]
    [InlineData("")]
    [InlineData(null)]
    public void IsValid_拒绝非法输入(string? version)
    {
        Assert.False(GameVersionFilter.IsValid(version));
    }

    [Fact]
    public void 地址拼装_版本号先经规范化()
    {
        var req = new ResourceSearcher.SearchRequest(ResourceTypes.Shader, new ResourceSearcher.SearchResult(), 40)
        {
            GameVersion = "1,.18.2",
        };
        var mrUrl = req.GetModrinthAddress("m", ignoreModLoaderFilter: false);
        Assert.Contains("versions:'1.18.2'", mrUrl);
        Assert.DoesNotContain("1,.18.2", mrUrl);
        var cfUrl = req.GetCurseForgeAddress("m", ignoreModLoaderFilter: false);
        Assert.Contains("gameVersion=1.18.2", cfUrl);
    }
}