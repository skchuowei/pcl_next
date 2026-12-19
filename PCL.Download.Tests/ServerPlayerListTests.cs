using PCL.Download.Servers;

namespace PCL.Download.Tests;

/// <summary>白名单 / OP 列表的文件级解析与序列化。</summary>
public class ServerPlayerListTests
{
    [Fact]
    public void ParseWhitelist_读取名字与UUID()
    {
        const string json = """
        [
          { "uuid": "069a79f4-44e9-4726-a5be-fca90e38aaf5", "name": "Notch" },
          { "uuid": "853c80ef3c3749fdaa49938b674adae6", "name": "jeb_" }
        ]
        """;
        var players = ServerPlayerList.ParseWhitelist(json);
        Assert.Equal(2, players.Count);
        Assert.Equal("Notch", players[0].Name);
        Assert.Equal("069a79f4-44e9-4726-a5be-fca90e38aaf5", players[0].Uuid);
        // 无横线的 UUID 也会归一化
        Assert.Equal("853c80ef-3c37-49fd-aa49-938b674adae6", players[1].Uuid);
    }

    [Fact]
    public void ParseWhitelist_空内容与坏JSON返回空列表()
    {
        Assert.Empty(ServerPlayerList.ParseWhitelist(null));
        Assert.Empty(ServerPlayerList.ParseWhitelist(""));
        Assert.Empty(ServerPlayerList.ParseWhitelist("   "));
        Assert.Empty(ServerPlayerList.ParseWhitelist("{ not json"));
        Assert.Empty(ServerPlayerList.ParseWhitelist("""{"uuid":"x","name":"y"}"""));
    }

    [Fact]
    public void ParseOps_读取等级与绕过人数上限()
    {
        const string json = """
        [ { "uuid": "069a79f444e94726a5befca90e38aaf5", "name": "Notch", "level": 4, "bypassesPlayerLimit": true } ]
        """;
        var ops = ServerPlayerList.ParseOps(json);
        var op = Assert.Single(ops);
        Assert.Equal("Notch", op.Name);
        Assert.Equal(4, op.Level);
        Assert.True(op.BypassesPlayerLimit);
    }

    [Fact]
    public void WriteWhitelist_往返一致且只写两个字段()
    {
        var json = ServerPlayerList.WriteWhitelist([
            new ServerPlayerEntry { Name = "Steve", Uuid = "00000000-0000-3000-8000-000000000001" }
        ]);
        Assert.Contains("\"name\": \"Steve\"", json);
        Assert.DoesNotContain("level", json);
        var players = ServerPlayerList.ParseWhitelist(json);
        var player = Assert.Single(players);
        Assert.Equal("Steve", player.Name);
        Assert.Equal("00000000-0000-3000-8000-000000000001", player.Uuid);
    }

    [Fact]
    public void WriteOps_写入等级并夹紧到1至4()
    {
        var json = ServerPlayerList.WriteOps([
            new ServerPlayerEntry { Name = "Alex", Uuid = "00000000-0000-3000-8000-000000000002", Level = 99 }
        ]);
        var player = Assert.Single(ServerPlayerList.ParseOps(json));
        Assert.Equal(4, player.Level);
    }

    [Theory]
    [InlineData("069A79F444E94726A5BEFCA90E38AAF5", "069a79f4-44e9-4726-a5be-fca90e38aaf5")]
    [InlineData("069a79f4-44e9-4726-a5be-fca90e38aaf5", "069a79f4-44e9-4726-a5be-fca90e38aaf5")]
    [InlineData("abc", "")]
    [InlineData("", "")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz", "")]
    public void NormalizeUuid_统一为小写带横线格式(string input, string expected)
        => Assert.Equal(expected, ServerPlayerList.NormalizeUuid(input));

    [Fact]
    public void OfflineUuid_符合版本3与RFC4122变体()
    {
        var uuid = ServerPlayerList.OfflineUuid("Steve");
        Assert.Equal(36, uuid.Length);
        Assert.Equal('3', uuid[14]);                       // 版本位
        Assert.Contains(uuid[19], "89ab");                 // 变体位
        Assert.Equal(uuid, ServerPlayerList.NormalizeUuid(uuid));
        // 同名稳定，不同名不同
        Assert.Equal(uuid, ServerPlayerList.OfflineUuid("Steve"));
        Assert.NotEqual(uuid, ServerPlayerList.OfflineUuid("Alex"));
        // 大小写不同也应视为不同玩家（Java 侧按名字原样计算）
        Assert.NotEqual(uuid, ServerPlayerList.OfflineUuid("steve"));
    }

    [Fact]
    public void Find_按名字或UUID命中()
    {
        var players = new List<ServerPlayerEntry>
        {
            new() { Name = "Notch", Uuid = "069a79f4-44e9-4726-a5be-fca90e38aaf5" }
        };
        Assert.NotNull(ServerPlayerList.Find(players, "notch"));
        Assert.NotNull(ServerPlayerList.Find(players, "069a79f444e94726a5befca90e38aaf5"));
        Assert.Null(ServerPlayerList.Find(players, "jeb_"));
        Assert.Null(ServerPlayerList.Find(players, " "));
    }
}