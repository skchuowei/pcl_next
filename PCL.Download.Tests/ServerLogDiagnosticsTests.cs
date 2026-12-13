using PCL.Download.Servers;

namespace PCL.Download.Tests;

/// <summary>服务端日志诊断：常见启动失败特征的识别与建议文案。</summary>
public class ServerLogDiagnosticsTests
{
    [Theory]
    [InlineData("You need to agree to the EULA in order to run the server", ServerIssueKind.EulaNotAccepted)]
    [InlineData("[12:00:00] [Server thread/ERROR]: Failed to load eula.txt", ServerIssueKind.EulaNotAccepted)]
    [InlineData("java.net.BindException: Address already in use: bind", ServerIssueKind.PortInUse)]
    [InlineData("[Server thread/ERROR]: Failed to bind to port", ServerIssueKind.PortInUse)]
    [InlineData("java.lang.UnsupportedClassVersionError: net/minecraft/server/Main", ServerIssueKind.JavaVersionTooOld)]
    [InlineData("java.lang.OutOfMemoryError: Java heap space", ServerIssueKind.OutOfMemory)]
    [InlineData("net.neoforged.neoforgespi.locating.ModFileDiscoveryException: Failed to load mods", ServerIssueKind.ModLoadFailure)]
    [InlineData("[Server thread/ERROR]: Error occurred while enabling LuckPerms v5.5.95", ServerIssueKind.PluginLoadFailure)]
    [InlineData("[Server thread/ERROR]: Failed to load world 'world'", ServerIssueKind.WorldLoadFailure)]
    public void DetectLine_命中常见故障(string line, ServerIssueKind expected)
    {
        var issue = ServerLogDiagnostics.DetectLine(line);
        Assert.NotNull(issue);
        Assert.Equal(expected, issue!.Kind);
        Assert.False(string.IsNullOrWhiteSpace(issue.Title));
        Assert.False(string.IsNullOrWhiteSpace(issue.Suggestion));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[12:00:00] [Server thread/INFO]: Done (3.421s)! For help, type \"help\"")]
    [InlineData("[12:00:00] [Server thread/INFO]: Preparing spawn area: 42%")]
    public void DetectLine_正常日志返回空(string line)
        => Assert.Null(ServerLogDiagnostics.DetectLine(line));

    [Fact]
    public void DetectFirst_返回首个命中项()
    {
        var issue = ServerLogDiagnostics.DetectFirst([
            "[INFO]: Starting minecraft server version 1.21.8",
            "[ERROR]: java.net.BindException: Address already in use: bind",
            "[ERROR]: java.lang.OutOfMemoryError: Java heap space"
        ]);
        Assert.Equal(ServerIssueKind.PortInUse, issue!.Kind);
    }

    [Fact]
    public void DetectFirst_全为正常日志时为null()
        => Assert.Null(ServerLogDiagnostics.DetectFirst(["[INFO]: Done", null, ""]));
}