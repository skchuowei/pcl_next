using System.Net.Http;
using System.Text.Json.Nodes;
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

    [Fact]
    public void ScriptLauncherWritesJvmArgsAndCallsRunBat()
    {
        var settings = new ServerLaunchSettings { MemoryMinMb = 2048, MemoryMaxMb = 6144 };
        ServerLayout.WriteStartScripts(_root, "run.bat", settings);

        var bat = File.ReadAllText(Path.Combine(_root, ServerLayout.StartBatFileName));
        Assert.Contains("call \"run.bat\" nogui", bat);
        Assert.DoesNotContain("-jar", bat);

        var jvm = File.ReadAllText(Path.Combine(_root, ServerLayout.JvmArgsFileName));
        Assert.Contains("-Xmx6144M", jvm);
        Assert.Contains("-Xms2048M", jvm);
    }

    [Fact]
    public void ScriptArgumentsAreReadFromRunBat()
    {
        File.WriteAllLines(Path.Combine(_root, "run.bat"),
        [
            "@echo off",
            "REM Add custom JVM arguments to the user_jvm_args.txt",
            "java @user_jvm_args.txt @libraries/net/minecraftforge/forge/1.20.1-47.2.0/win_args.txt %*",
            "pause"
        ]);

        var args = ServerLayout.TryReadScriptArguments(_root, "run.bat");
        Assert.NotNull(args);
        Assert.Equal(
            ["@user_jvm_args.txt", "@libraries/net/minecraftforge/forge/1.20.1-47.2.0/win_args.txt", "nogui"],
            args);
    }

    [Fact]
    public void ScriptArgumentsReturnNullWhenScriptHasNoWinArgs()
    {
        File.WriteAllText(Path.Combine(_root, "run.bat"), "@echo off\r\necho hello\r\npause");
        Assert.Null(ServerLayout.TryReadScriptArguments(_root, "run.bat"));
    }

    [Fact]
    public void ForgeServerResolvesInstallerAndBuildList()
    {
        var api = new FakeApi().Map("/forge/minecraft/1.20.1", """
            [
              { "version": "47.2.0", "branch": null, "modified": "2024-01-01T00:00:00+0000",
                "files": [ { "category": "installer", "format": "jar", "hash": "A" } ] },
              { "version": "47.1.0", "branch": null, "modified": "2023-12-01T00:00:00+0000",
                "files": [ { "category": "installer", "format": "jar", "hash": "B" } ] }
            ]
            """);
        var catalog = new ServerCoreCatalog(api, McVersionSourceMode.MirrorFirst);

        var builds = catalog.GetBuilds(ServerCoreKind.Forge, "1.20.1");
        Assert.Equal(2, builds.Count);
        Assert.Equal("47.2.0", builds[0].Id);

        var plan = catalog.Resolve(new ServerCoreChoice(ServerCoreKind.Forge, "1.20.1", LoaderVersion: "47.1.0"), _root);
        Assert.True(plan.NeedsInstaller);
        Assert.NotNull(plan.Installer);
        Assert.Equal("forge-installer.jar", plan.Installer!.InstallerFileName);
        Assert.Equal("47.1.0", plan.Choice.LoaderVersion);

        var file = Assert.Single(plan.Files);
        Assert.EndsWith("forge-installer.jar", file.LocalPath);
        Assert.Contains(file.Sources, url => url.Contains("bmclapi2.bangbang93.com/maven/net/minecraftforge/forge/1.20.1-47.1.0/"));
        Assert.Contains(file.Sources, url => url.Contains("files.minecraftforge.net/maven/net/minecraftforge/forge/1.20.1-47.1.0/"));
    }

    [Fact]
    public void NeoForgeServerResolvesInstallerAndBuildList()
    {
        var api = new FakeApi()
            .Map(LoaderListSources.NeoForgeMirrorLatestUrl,
                """{ "isSnapshot": false, "versions": ["20.4.30", "20.4.29-beta"] }""".PadRight(200, ' '))
            .Map(LoaderListSources.NeoForgeMirrorLegacyUrl,
                """{ "isSnapshot": false, "versions": [] }""".PadRight(200, ' '));
        var catalog = new ServerCoreCatalog(api, McVersionSourceMode.MirrorFirst);

        var builds = catalog.GetBuilds(ServerCoreKind.NeoForge, "1.20.4");
        Assert.Equal(2, builds.Count);
        Assert.Equal("20.4.30", builds[0].Id); // 稳定版优先作为默认

        var plan = catalog.Resolve(new ServerCoreChoice(ServerCoreKind.NeoForge, "1.20.4", LoaderVersion: "20.4.30"), _root);
        Assert.True(plan.NeedsInstaller);
        Assert.Equal("neoforge-installer.jar", plan.Installer!.InstallerFileName);
        var file = Assert.Single(plan.Files);
        Assert.Contains(file.Sources,
            url => url.Contains("maven.neoforged.net/releases/net/neoforged/neoforge/20.4.30/neoforge-20.4.30-installer.jar"));
    }

    [Fact]
    public void FoliaUsesPaperFillProject()
    {
        var api = new FakeApi().Map("fill.papermc.io/v3/projects/folia/versions/1.21.8/builds", """
            [
              { "id": 42, "channel": "STABLE", "time": "2026-01-01T00:00:00Z",
                "downloads": { "server:default": {
                    "url": "https://fill-data.papermc.io/v3/objects/folia-42.jar",
                    "checksums": { "sha256": "AAAA" }, "size": 1234 } } }
            ]
            """);
        var catalog = new ServerCoreCatalog(api, McVersionSourceMode.MirrorFirst);

        var plan = catalog.Resolve(new ServerCoreChoice(ServerCoreKind.Folia, "1.21.8"), _root);
        Assert.False(plan.NeedsInstaller);
        Assert.Equal("server.jar", plan.JarName);
        Assert.Equal("42", plan.Choice.Build);
        Assert.Equal("AAAA", Assert.Single(plan.Files).Sha256);
    }

    [Fact]
    public void InstallerDetectPrefersRunScript()
    {
        File.WriteAllText(Path.Combine(_root, "run.bat"), "java @user_jvm_args.txt %*");
        File.WriteAllText(Path.Combine(_root, "forge-1.21.1-52.0.1.jar"), "jar");

        var result = ForgelikeServerInstaller.DetectInstalled(_root);
        Assert.True(result.IsScriptLauncher);
        Assert.Equal("run.bat", result.JarName);
    }

    [Fact]
    public void InstallerDetectFallsBackToCoreJarIgnoringInstaller()
    {
        File.WriteAllText(Path.Combine(_root, "forge-1.16.5-36.2.39-installer.jar"), "installer");
        File.WriteAllText(Path.Combine(_root, "forge-1.16.5-36.2.39.jar"), "server");

        var result = ForgelikeServerInstaller.DetectInstalled(_root);
        Assert.False(result.IsScriptLauncher);
        Assert.Equal("forge-1.16.5-36.2.39.jar", result.JarName);
    }

    [Fact]
    public void InstallerDetectThrowsWhenNothingFound()
    {
        Assert.Throws<ServerCoreException>(() => ForgelikeServerInstaller.DetectInstalled(_root));
    }

    /// <summary>测试用请求器：按 URL 子串返回固定文本，未命中按 404 处理。</summary>
    private sealed class FakeApi : IResourceApi, IDirectTextResourceApi, IDirectResourceApi
    {
        private readonly List<(string Part, string Body)> _routes = [];

        public FakeApi Map(string urlPart, string body)
        {
            _routes.Add((urlPart, body));
            return this;
        }

        public string RequestDirectText(string url, TimeSpan timeout)
        {
            foreach (var (part, body) in _routes)
                if (url.Contains(part, StringComparison.Ordinal)) return body;
            throw new ResourceRequestException(ResourceRequestErrorKind.NotFound, url, "HTTP 404 Not Found", 404);
        }

        public JsonNode RequestDirect(string url, TimeSpan timeout) => JsonNode.Parse(RequestDirectText(url, timeout))!;

        public JsonNode Request(string url, HttpMethod? method = null, string? content = null, string? contentType = null)
            => JsonNode.Parse(RequestDirectText(url, TimeSpan.FromSeconds(1)))!;
    }
}
