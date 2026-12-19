using PCL.Core.Hotfix;

namespace PCL.Core.Tests;

public class HotfixIndexTests
{
    private const string Sha = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static string BuildIndex(string minSupported = "0", string channels = "", string patchesExtra = "")
    {
        if (string.IsNullOrEmpty(channels))
        {
            channels = $$"""
                {
                  "nextMinVersionCode": 101010000,
                  "nextMaxVersionCode": 0,
                  "extensionVersion": "1.0.0",
                  "url": "packages/a-1.0.0.pclnx",
                  "sha256": "{{Sha}}",
                  "size": 123
                }
                """;
        }
        return $$"""
            {
              "schema": 1,
              "name": "test",
              "minSupportedNextVersionCode": {{minSupported}},
              "supportEndedMessage": "已停止支持",
              "patches": [
                {
                  "id": "mc2shell",
                  "extensionId": "official.hotfix.mc2shell",
                  "name": "Minecraft2Shell 修复",
                  "severity": "critical",
                  "channels": [{{channels}}]
                  {{patchesExtra}}
                }
              ]
            }
            """;
    }

    [Fact]
    public void Parse_ValidIndex_SelectsCoveringChannel()
    {
        var index = HotfixIndex.Parse(BuildIndex(), out string error);

        Assert.NotNull(index);
        Assert.Equal("", error);
        var result = index!.Select(101010519);

        Assert.Equal(HotfixSelectionKind.Supported, result.Kind);
        Assert.Single(result.Selected);
        Assert.Equal("official.hotfix.mc2shell", result.Selected[0].Patch.ExtensionId);
        Assert.Equal("1.0.0", result.Selected[0].Channel.ExtensionVersion);
    }

    [Fact]
    public void Select_BelowMinSupported_IsUnsupported()
    {
        var index = HotfixIndex.Parse(BuildIndex(minSupported: "200000000"), out _)!;

        var result = index.Select(101010519);

        Assert.Equal(HotfixSelectionKind.Unsupported, result.Kind);
        Assert.Empty(result.Selected);
        Assert.Equal("已停止支持", result.Message);
    }

    [Fact]
    public void Select_AtMinSupported_IsStillSupported()
    {
        var index = HotfixIndex.Parse(BuildIndex(minSupported: "101010519"), out _)!;

        var result = index.Select(101010519);

        Assert.Equal(HotfixSelectionKind.Supported, result.Kind);
        Assert.Single(result.Selected);
    }

    [Fact]
    public void Select_OutsideAllChannels_NoApplicableChannel()
    {
        var channels = $$"""
            {
              "nextMinVersionCode": 200000000,
              "nextMaxVersionCode": 200999999,
              "extensionVersion": "1.0.0",
              "url": "packages/a.pclnx",
              "sha256": "{{Sha}}"
            }
            """;
        var index = HotfixIndex.Parse(BuildIndex(channels: channels), out _)!;

        var result = index.Select(101010519);

        Assert.Equal(HotfixSelectionKind.NoApplicableChannel, result.Kind);
        Assert.Empty(result.Selected);
    }

    [Fact]
    public void Select_MultipleChannels_PicksHighestExtensionVersionInRange()
    {
        var channels = $$"""
            {
              "nextMinVersionCode": 100000000,
              "nextMaxVersionCode": 110000000,
              "extensionVersion": "1.2.0",
              "url": "packages/a-1.2.0.pclnx",
              "sha256": "{{Sha}}"
            },
            {
              "nextMinVersionCode": 101000000,
              "nextMaxVersionCode": 101999999,
              "extensionVersion": "1.10.0",
              "url": "packages/a-1.10.0.pclnx",
              "sha256": "{{Sha}}"
            },
            {
              "nextMinVersionCode": 101000000,
              "nextMaxVersionCode": 101999999,
              "extensionVersion": "1.9.9",
              "url": "packages/a-1.9.9.pclnx",
              "sha256": "{{Sha}}"
            }
            """;
        var index = HotfixIndex.Parse(BuildIndex(channels: channels), out _)!;

        var result = index.Select(101010519);

        Assert.Equal(HotfixSelectionKind.Supported, result.Kind);
        Assert.Equal("1.10.0", result.Selected[0].Channel.ExtensionVersion);
    }

    [Fact]
    public void Select_RangeBounds_AreInclusive()
    {
        var channels = $$"""
            {
              "nextMinVersionCode": 101010519,
              "nextMaxVersionCode": 101010519,
              "extensionVersion": "1.0.0",
              "url": "https://example.com/a.pclnx",
              "sha256": "{{Sha}}"
            }
            """;
        var index = HotfixIndex.Parse(BuildIndex(channels: channels), out _)!;

        Assert.Single(index.Select(101010519).Selected);
        Assert.Empty(index.Select(101010518).Selected);
        Assert.Empty(index.Select(101010520).Selected);
    }

    [Theory]
    [InlineData("1.0.0", "1.0.0", 0)]
    [InlineData("1.10.0", "1.9.9", 1)]
    [InlineData("2.0", "1.99.99", 1)]
    [InlineData("1.0.0", "1.0.0-rc.1", 1)]
    [InlineData("1.0.0-rc.2", "1.0.0-rc.1", 1)]
    public void CompareVersions_Works(string a, string b, int expectedSign)
    {
        int actual = HotfixIndex.CompareVersions(a, b);
        Assert.Equal(Math.Sign(expectedSign), Math.Sign(actual));
    }

    [Fact]
    public void Parse_InvalidSchema_Fails()
    {
        string json = BuildIndex().Replace("\"schema\": 1", "\"schema\": 2");
        Assert.Null(HotfixIndex.Parse(json, out string error));
        Assert.Contains("schema", error);
    }

    [Fact]
    public void Parse_BadSha_Fails()
    {
        string json = BuildIndex().Replace(Sha, "xyz");
        Assert.Null(HotfixIndex.Parse(json, out string error));
        Assert.Contains("sha256", error);
    }

    [Fact]
    public void Parse_ReversedRange_Fails()
    {
        var channels = $$"""
            {
              "nextMinVersionCode": 200,
              "nextMaxVersionCode": 100,
              "extensionVersion": "1.0.0",
              "url": "packages/a.pclnx",
              "sha256": "{{Sha}}"
            }
            """;
        Assert.Null(HotfixIndex.Parse(BuildIndex(channels: channels), out string error));
        Assert.Contains("颠倒", error);
    }

    [Fact]
    public void Parse_RelativeUrlWithTraversal_Fails()
    {
        var channels = $$"""
            {
              "extensionVersion": "1.0.0",
              "url": "../evil/a.pclnx",
              "sha256": "{{Sha}}"
            }
            """;
        Assert.Null(HotfixIndex.Parse(BuildIndex(channels: channels), out string error));
        Assert.Contains("url", error);
    }

    [Fact]
    public void Parse_HttpAbsoluteUrl_IsAccepted()
    {
        var channels = $$"""
            {
              "extensionVersion": "1.0.0",
              "url": "https://raw.githubusercontent.com/x/y/main/a.pclnx",
              "sha256": "{{Sha}}"
            }
            """;
        Assert.NotNull(HotfixIndex.Parse(BuildIndex(channels: channels), out _));
    }
}