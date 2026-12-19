using PCL.Core.Link;

namespace PCL.Core.Tests;

public class PclLinkModesTests
{
    [Fact]
    public void 目录里的id唯一且非空()
    {
        var ids = PclLinkModes.All.Select(m => m.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(PclLinkModes.All, m =>
        {
            Assert.False(string.IsNullOrWhiteSpace(m.Id));
            Assert.False(string.IsNullOrWhiteSpace(m.Name));
            Assert.False(string.IsNullOrWhiteSpace(m.Summary));
            Assert.InRange(m.Percent, 0, 100);
        });
    }

    [Fact]
    public void 每种方式都注明完成度且未实现的不可用()
    {
        Assert.All(PclLinkModes.All, m => Assert.False(string.IsNullOrWhiteSpace(m.CompletionLabel)));
        foreach (PclLinkModeInfo info in PclLinkModes.All)
        {
            Assert.Equal(info.Completion != PclLinkModeCompletion.Planned, info.Implemented);
        }
        // Next 大厅是当前唯一可用的方式；ce / terracotta 明确标成未实现
        Assert.True(PclLinkModes.Get(PclLinkMode.Next).Implemented);
        Assert.Equal(PclLinkModeCompletion.Complete, PclLinkModes.Get(PclLinkMode.Next).Completion);
        Assert.False(PclLinkModes.Get(PclLinkMode.PclCe).Implemented);
        Assert.False(PclLinkModes.Get(PclLinkMode.Terracotta).Implemented);
    }

    [Fact]
    public void 按id和别名都能解析联机方式()
    {
        Assert.True(PclLinkModes.TryParse("next", out PclLinkMode next));
        Assert.Equal(PclLinkMode.Next, next);
        Assert.True(PclLinkModes.TryParse("CE", out PclLinkMode ce));
        Assert.Equal(PclLinkMode.PclCe, ce);
        Assert.True(PclLinkModes.TryParse("陶瓦", out PclLinkMode terracotta));
        Assert.Equal(PclLinkMode.Terracotta, terracotta);
    }

    [Fact]
    public void 未知识别串解析失败()
    {
        Assert.False(PclLinkModes.TryParse("unknown-mode", out _));
        Assert.False(PclLinkModes.TryParse("", out _));
        Assert.False(PclLinkModes.TryParse(null, out _));
    }
}