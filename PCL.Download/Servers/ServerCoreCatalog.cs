using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Nodes;

namespace PCL.Download.Servers;

/// <summary>
/// 服务端核心元数据与安装计划解析。P0 支持原版 / Paper / Purpur / Folia / Fabric / Forge / NeoForge。
/// </summary>
public sealed class ServerCoreCatalog
{
    private const string PaperFillBase = "https://fill.papermc.io/v3/projects";
    private const string FabricMetaBase = "https://meta.fabricmc.net/v2";
    private const string BmclapiBase = "https://bmclapi2.bangbang93.com";

    private readonly IResourceApi _api;
    private readonly McVersionSourceMode _manifestMode;
    private readonly McVersionManifestClient _manifestClient;
    private readonly LoaderListClient _loaderList;
    private McVersionManifest? _manifest;

    // 构建列表缓存：同一个（核心, MC 版本）只向官网请求一次。
    // 服务端页每次进入加载器步骤都会对 5 个核心各发一次请求，不缓存的话来回切版本要反复等网络；
    // 空结果同样缓存（表示该版本确实没有这个核心），避免失败/不兼容的情况每次重试再等一次超时。
    // 用静态字段：页面实例会随导航重建，实例级缓存活不过一次页面切换。
    private static readonly ConcurrentDictionary<(ServerCoreKind Kind, string Version), IReadOnlyList<ServerCoreVersionOption>> BuildCache = new();

    public ServerCoreCatalog(IResourceApi? api = null, McVersionSourceMode manifestMode = McVersionSourceMode.OfficialFirst)
    {
        _api = api ?? ResourceApi.Resolve(null);
        _manifestMode = manifestMode;
        _manifestClient = new McVersionManifestClient(_api);
        _loaderList = new LoaderListClient(_api);
    }

    /// <summary>可选的 Minecraft 正式版（新到旧）。</summary>
    public IReadOnlyList<ServerCoreVersionOption> GetGameVersions(bool includeSnapshots = false)
    {
        var manifest = GetManifest();
        return manifest.Versions
            .Where(v => includeSnapshots || string.Equals(v.Type, "release", StringComparison.Ordinal))
            .Select((v, i) => new ServerCoreVersionOption(v.Id, v.Id, i == 0))
            .ToList();
    }

    /// <summary>指定核心在某个 MC 版本下的构建 / 加载器版本。</summary>
    public IReadOnlyList<ServerCoreVersionOption> GetBuilds(ServerCoreKind kind, string minecraftVersion)
    {
        if (string.IsNullOrEmpty(minecraftVersion))
            return [];
        var key = (kind, minecraftVersion);
        if (BuildCache.TryGetValue(key, out var cached))
            return cached;
        // 失败会以异常抛出，不进缓存，下次仍可重试
        var result = kind switch
        {
            ServerCoreKind.Paper => GetPaperLikeBuilds("paper", minecraftVersion),
            ServerCoreKind.Folia => GetPaperLikeBuilds("folia", minecraftVersion),
            ServerCoreKind.Fabric => GetFabricLoaderVersions(minecraftVersion),
            ServerCoreKind.Vanilla => [],
            ServerCoreKind.Purpur => GetPurpurBuilds(minecraftVersion),
            ServerCoreKind.Forge => GetForgeVersions(minecraftVersion),
            ServerCoreKind.NeoForge => GetNeoForgeVersions(minecraftVersion),
            _ => throw new ServerCoreException($"{kind} 服务端尚未接入下载")
        };
        BuildCache[key] = result;
        return result;
    }

    /// <summary>解析下载计划；只做元数据请求，不下载文件。</summary>
    public ServerCorePlan Resolve(ServerCoreChoice choice, string targetDirectory)
    {
        if (string.IsNullOrWhiteSpace(choice.MinecraftVersion))
            throw new ServerCoreException("请选择 Minecraft 版本");
        if (string.IsNullOrWhiteSpace(targetDirectory))
            throw new ServerCoreException("请选择服务器安装目录");

        targetDirectory = AddSlashSuffix(Path.GetFullPath(targetDirectory));
        Directory.CreateDirectory(targetDirectory);

        return choice.Kind switch
        {
            ServerCoreKind.Vanilla => ResolveVanilla(choice, targetDirectory),
            ServerCoreKind.Paper => ResolvePaperLike(choice, targetDirectory, "paper"),
            ServerCoreKind.Folia => ResolvePaperLike(choice, targetDirectory, "folia"),
            ServerCoreKind.Purpur => ResolvePurpur(choice, targetDirectory),
            ServerCoreKind.Fabric => ResolveFabric(choice, targetDirectory),
            ServerCoreKind.Forge => ResolveForgelike(choice, targetDirectory, isNeoForge: false),
            ServerCoreKind.NeoForge => ResolveForgelike(choice, targetDirectory, isNeoForge: true),
            _ => throw new ServerCoreException($"{choice.Kind} 服务端尚未接入下载（P1）")
        };
    }

    /// <summary>该 MC 版本建议的 Java 主版本。</summary>
    public static int RequiredJavaMajor(string minecraftVersion)
    {
        if (string.IsNullOrWhiteSpace(minecraftVersion)) return 21;
        var version = minecraftVersion.Trim();
        // 26.x 起要求 Java 25；快照无法可靠推断，按 21 处理并由运行时再报错。
        if (version.StartsWith("26.", StringComparison.Ordinal)) return 25;
        if (version.Contains('w', StringComparison.OrdinalIgnoreCase)) return 21;

        var parts = version.Split('.');
        if (parts.Length < 2 || !int.TryParse(parts[0], out var major) || major != 1) return 21;
        if (!int.TryParse(parts[1], out var minor)) return 21;
        if (minor >= 20 && parts.Length >= 3 && int.TryParse(parts[2], out var patch) && (minor > 20 || patch >= 5)) return 21;
        if (minor >= 18) return 17;
        if (minor == 17) return 16;
        return 8;
    }

    private McVersionManifest GetManifest()
    {
        if (_manifest is not null) return _manifest;
        try
        {
            _manifest = _manifestClient.Fetch(_manifestMode);
            return _manifest;
        }
        catch (Exception ex)
        {
            throw new ServerCoreException("获取 Minecraft 版本列表失败，请检查网络后重试", ex);
        }
    }

    private ServerCorePlan ResolveVanilla(ServerCoreChoice choice, string targetDirectory)
    {
        var manifest = GetManifest();
        var jsonUrl = manifest.GetVersionJsonUrl(choice.MinecraftVersion)
                      ?? throw new ServerCoreException($"版本列表中找不到 {choice.MinecraftVersion}");

        JsonObject versionJson;
        try
        {
            var root = GetJson(jsonUrl, TimeSpan.FromSeconds(30));
            versionJson = root as JsonObject
                          ?? throw new ServerCoreException("版本 JSON 根节点不是对象");
        }
        catch (ServerCoreException) { throw; }
        catch (Exception ex)
        {
            throw new ServerCoreException("下载版本 JSON 失败", ex);
        }

        if (versionJson["downloads"]?["server"] is not JsonObject server)
            throw new ServerCoreException("该版本没有可用的官方服务端下载");

        var url = server["url"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(url))
            throw new ServerCoreException("官方服务端下载地址为空");

        var sources = new List<string> { url };
        var mirror = MapMojangUrl(url);
        if (!string.IsNullOrEmpty(mirror) && !string.Equals(mirror, url, StringComparison.Ordinal))
            sources.Add(mirror);

        var size = server["size"]?.GetValue<long>() ?? -1;
        var sha1 = server["sha1"]?.GetValue<string>();
        var jarName = "server.jar";
        return new ServerCorePlan
        {
            Choice = choice,
            TargetDirectory = targetDirectory,
            JarName = jarName,
            Files =
            [
                new ServerCoreFile
                {
                    Sources = sources,
                    LocalPath = Path.Combine(targetDirectory, jarName),
                    Sha1 = sha1,
                    Size = size
                }
            ]
        };
    }

    private ServerCorePlan ResolvePaperLike(ServerCoreChoice choice, string targetDirectory, string projectId)
    {
        var display = choice.Kind.ToString();
        var builds = GetPaperLikeBuildNodes(projectId, choice.MinecraftVersion);
        if (builds.Count == 0)
            throw new ServerCoreException($"{display} 没有 {choice.MinecraftVersion} 的可用构建");

        JsonObject? build = null;
        if (!string.IsNullOrWhiteSpace(choice.Build))
            build = builds.FirstOrDefault(b => string.Equals(b["id"]?.ToString(), choice.Build, StringComparison.Ordinal));
        build ??= builds.FirstOrDefault(b => string.Equals(b["channel"]?.GetValue<string>(), "STABLE", StringComparison.OrdinalIgnoreCase));
        build ??= builds[0];

        if (build["downloads"]?["server:default"] is not JsonObject download)
            throw new ServerCoreException($"{display} 构建缺少 server:default 下载项");

        var url = download["url"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(url))
            throw new ServerCoreException($"{display} 下载地址为空");

        var actualChoice = choice with { Build = build["id"]?.ToString() };
        return new ServerCorePlan
        {
            Choice = actualChoice,
            TargetDirectory = targetDirectory,
            JarName = "server.jar",
            Files =
            [
                new ServerCoreFile
                {
                    Sources = [url],
                    LocalPath = Path.Combine(targetDirectory, "server.jar"),
                    Sha256 = download["checksums"]?["sha256"]?.GetValue<string>(),
                    Size = download["size"]?.GetValue<long>() ?? -1
                }
            ]
        };
    }

    private ServerCorePlan ResolvePurpur(ServerCoreChoice choice, string targetDirectory)
    {
        var root = GetJson($"https://api.purpurmc.org/v2/purpur/{Uri.EscapeDataString(choice.MinecraftVersion)}", TimeSpan.FromSeconds(30));
        var builds = root?["builds"]?["all"] as JsonArray
                     ?? throw new ServerCoreException($"Purpur 没有 {choice.MinecraftVersion} 的可用构建");
        var build = string.IsNullOrWhiteSpace(choice.Build)
            ? root?["builds"]?["latest"]?.ToString()
            : choice.Build;
        if (string.IsNullOrWhiteSpace(build) || !builds.Any(b => string.Equals(b?.ToString(), build, StringComparison.Ordinal)))
            throw new ServerCoreException($"Purpur 构建 {build} 不存在");

        var url = $"https://api.purpurmc.org/v2/purpur/{Uri.EscapeDataString(choice.MinecraftVersion)}/{Uri.EscapeDataString(build)}/download";
        return new ServerCorePlan
        {
            Choice = choice with { Build = build },
            TargetDirectory = targetDirectory,
            JarName = "server.jar",
            Files =
            [
                new ServerCoreFile
                {
                    Sources = [url],
                    LocalPath = Path.Combine(targetDirectory, "server.jar"),
                    Size = -1
                }
            ]
        };
    }

    private ServerCorePlan ResolveFabric(ServerCoreChoice choice, string targetDirectory)
    {
        var loaders = GetFabricLoaderNodes(choice.MinecraftVersion);
        if (loaders.Count == 0)
            throw new ServerCoreException($"Fabric 没有 {choice.MinecraftVersion} 的可用加载器");

        var requestedLoader = choice.LoaderVersion?.Trim();
        var loaderNode = string.IsNullOrWhiteSpace(requestedLoader)
            ? null
            : loaders.FirstOrDefault(l => string.Equals(
                l["loader"]?["version"]?.GetValue<string>(), requestedLoader, StringComparison.Ordinal));
        if (!string.IsNullOrWhiteSpace(requestedLoader) && loaderNode is null)
            throw new ServerCoreException($"Fabric 加载器 {requestedLoader} 不适用于 Minecraft {choice.MinecraftVersion}");

        string? loaderVersion = loaderNode?["loader"]?["version"]?.GetValue<string>();
        loaderVersion ??= loaders.FirstOrDefault(l => l["loader"]?["stable"]?.GetValue<bool>() == true)?["loader"]?["version"]?.GetValue<string>()
                          ?? loaders[0]["loader"]?["version"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(loaderVersion))
            throw new ServerCoreException("无法确定 Fabric 加载器版本");

        var installer = GetFabricInstallerVersion();
        var url = $"{FabricMetaBase}/versions/loader/{Uri.EscapeDataString(choice.MinecraftVersion)}/{Uri.EscapeDataString(loaderVersion)}/{Uri.EscapeDataString(installer)}/server/jar";
        return new ServerCorePlan
        {
            Choice = choice with { LoaderVersion = loaderVersion },
            TargetDirectory = targetDirectory,
            JarName = "server.jar",
            Files =
            [
                new ServerCoreFile
                {
                    Sources = [url],
                    LocalPath = Path.Combine(targetDirectory, "server.jar"),
                    Size = -1
                }
            ]
        };
    }

    /// <summary>
    /// Forge / NeoForge 服务端：先下安装器，再由调用方执行 <c>--installServer</c>。
    /// 最终启动入口不是固定 jar 名，因此 <see cref="ServerCorePlan.JarName"/> 只是占位，
    /// 安装结束后必须用 <see cref="ForgelikeServerInstaller.DetectInstalled"/> 覆盖。
    /// </summary>
    private ServerCorePlan ResolveForgelike(ServerCoreChoice choice, string targetDirectory, bool isNeoForge)
    {
        var display = isNeoForge ? "NeoForge" : "Forge";
        var mc = choice.MinecraftVersion;
        var installerFileName = isNeoForge ? "neoforge-installer.jar" : "forge-installer.jar";

        string loaderVersion;
        ForgelikeInstallerFile installer;

        if (isNeoForge)
        {
            var entries = GetNeoForgeEntries(mc);
            if (entries.Count == 0)
                throw new ServerCoreException($"{display} 没有 {mc} 的可用版本");

            var requested = choice.LoaderVersion?.Trim();
            var entry = string.IsNullOrWhiteSpace(requested)
                ? entries.FirstOrDefault(e => !e.IsBeta) ?? entries[0]
                : entries.FirstOrDefault(e => string.Equals(e.ApiName, requested, StringComparison.Ordinal));
            if (entry is null)
                throw new ServerCoreException($"{display} {requested} 不适用于 Minecraft {mc}");

            loaderVersion = entry.ApiName;
            installer = ForgelikeInstaller.BuildNeoForgeInstaller(mc, loaderVersion);
        }
        else
        {
            var entries = GetForgeEntries(mc);
            if (entries.Count == 0)
                throw new ServerCoreException($"{display} 没有 {mc} 的可用版本");

            var requested = choice.LoaderVersion?.Trim();
            var entry = string.IsNullOrWhiteSpace(requested)
                ? entries.FirstOrDefault(e => e.IsRecommended) ?? entries[0]
                : entries.FirstOrDefault(e => string.Equals(e.VersionName, requested, StringComparison.Ordinal));
            if (entry is null)
                throw new ServerCoreException($"{display} {requested} 不适用于 Minecraft {mc}");

            loaderVersion = entry.VersionName;
            installer = ForgelikeInstaller.BuildForgeInstaller(mc, entry.FileVersion, "installer", "jar", null);
        }

        return new ServerCorePlan
        {
            Choice = choice with { LoaderVersion = loaderVersion },
            TargetDirectory = targetDirectory,
            JarName = ServerLayout.DefaultJarName, // 占位：安装完成后由产物探测替换
            NeedsInstaller = true,
            Installer = new ServerInstallerSpec
            {
                InstallerFileName = installerFileName,
                // NeoForge 的 maven（maven.neoforged.net）国内基本连不通，默认走 BMCLAPI 镜像；
                // 镜像缺文件时安装器会回退官方源重试一次（见 ForgelikeServerInstaller）。
                MirrorUrl = choice.Kind == ServerCoreKind.NeoForge ? "https://bmclapi2.bangbang93.com/maven" : null
            },
            Files =
            [
                new ServerCoreFile
                {
                    Sources = installer.Urls,
                    LocalPath = Path.Combine(targetDirectory, installerFileName),
                    Size = -1
                }
            ]
        };
    }

    private IReadOnlyList<ServerCoreVersionOption> GetPaperLikeBuilds(string projectId, string minecraftVersion)
    {
        return GetPaperLikeBuildNodes(projectId, minecraftVersion)
            .Select((b, i) =>
            {
                var id = b["id"]?.ToString() ?? "";
                var channel = b["channel"]?.GetValue<string>() ?? "";
                var time = b["time"]?.GetValue<string>() ?? "";
                var display = $"build {id}" +
                              (string.IsNullOrEmpty(channel) ? "" : $" · {channel}") +
                              (string.IsNullOrEmpty(time) ? "" : $" · {time.Replace('T', ' ').Split('.')[0]}");
                return new ServerCoreVersionOption(id, display, i == 0);
            })
            .ToList();
    }

    private List<JsonObject> GetPaperLikeBuildNodes(string projectId, string minecraftVersion)
    {
        var root = GetJson($"{PaperFillBase}/{Uri.EscapeDataString(projectId)}/versions/{Uri.EscapeDataString(minecraftVersion)}/builds", TimeSpan.FromSeconds(30));
        if (root is not JsonArray array)
            throw new ServerCoreException($"{projectId} 构建列表格式异常（{minecraftVersion}）");
        return array.OfType<JsonObject>().ToList();
    }

    private IReadOnlyList<ServerCoreVersionOption> GetPurpurBuilds(string minecraftVersion)
    {
        var root = GetJson($"https://api.purpurmc.org/v2/purpur/{Uri.EscapeDataString(minecraftVersion)}", TimeSpan.FromSeconds(30));
        var all = root?["builds"]?["all"] as JsonArray;
        if (all is null) return [];
        var latest = root?["builds"]?["latest"]?.ToString();
        return all.Select(b => b?.ToString() ?? "")
            .Where(b => b.Length > 0)
            .Select(b => new ServerCoreVersionOption(b, b == latest ? $"{b} · 最新" : b, b == latest))
            .ToList();
    }

    private List<ForgeVersionEntry> GetForgeEntries(string minecraftVersion)
    {
        var result = _loaderList.FetchForgeVersions(minecraftVersion, null, _manifestMode);
        if (result is null) return [];
        return result.Items
            .Where(e => string.Equals(e.Inherit, minecraftVersion, StringComparison.Ordinal))
            .OrderByDescending(e => e.Version)
            .ToList();
    }

    private IReadOnlyList<ServerCoreVersionOption> GetForgeVersions(string minecraftVersion)
    {
        var entries = GetForgeEntries(minecraftVersion);
        return entries.Select((e, i) => new ServerCoreVersionOption(
                e.VersionName,
                e.VersionName
                + (string.IsNullOrEmpty(e.Branch) ? "" : $" · {e.Branch}")
                + (e.IsRecommended ? " · 推荐" : ""),
                e.IsRecommended || i == 0))
            .ToList();
    }

    private List<NeoForgeListEntry> GetNeoForgeEntries(string minecraftVersion)
    {
        var result = _loaderList.FetchNeoForge(_manifestMode);
        if (result is null) return [];
        return result.Items
            .Where(e => string.Equals(e.Inherit, minecraftVersion, StringComparison.Ordinal))
            .OrderByDescending(e => e.Version)
            .ToList();
    }

    private IReadOnlyList<ServerCoreVersionOption> GetNeoForgeVersions(string minecraftVersion)
    {
        var entries = GetNeoForgeEntries(minecraftVersion);
        var firstStable = entries.FirstOrDefault(e => !e.IsBeta)?.ApiName;
        return entries.Select(e => new ServerCoreVersionOption(
                e.ApiName,
                e.VersionName + (e.IsBeta ? " · Beta" : ""),
                string.Equals(e.ApiName, firstStable, StringComparison.Ordinal)))
            .ToList();
    }

    private IReadOnlyList<ServerCoreVersionOption> GetFabricLoaderVersions(string minecraftVersion)
    {
        var options = GetFabricLoaderNodes(minecraftVersion)
            .Select(l =>
            {
                var id = l["loader"]?["version"]?.GetValue<string>() ?? "";
                var stable = l["loader"]?["stable"]?.GetValue<bool>() == true;
                return new { Option = new ServerCoreVersionOption(id, id + (stable ? " · 稳定" : ""), stable), Stable = stable };
            })
            .Where(x => x.Option.Id.Length > 0)
            .OrderByDescending(x => x.Stable)
            .Select(x => x.Option)
            .ToList();
        return options;
    }

    private List<JsonObject> GetFabricLoaderNodes(string minecraftVersion)
    {
        var root = GetJson($"{FabricMetaBase}/versions/loader/{Uri.EscapeDataString(minecraftVersion)}", TimeSpan.FromSeconds(30));
        if (root is not JsonArray array)
            throw new ServerCoreException($"Fabric 加载器列表格式异常（{minecraftVersion}）");
        return array.OfType<JsonObject>().ToList();
    }

    private string GetFabricInstallerVersion()
    {
        var root = GetJson($"{FabricMetaBase}/versions/installer", TimeSpan.FromSeconds(30));
        var installers = (root as JsonArray)?.OfType<JsonObject>().ToList();
        if (installers is null || installers.Count == 0)
            throw new ServerCoreException("无法获取 Fabric 安装器版本");
        var first = installers.FirstOrDefault(i => i["stable"]?.GetValue<bool>() == true) ?? installers[0];
        return first["version"]?.GetValue<string>()
               ?? throw new ServerCoreException("无法获取 Fabric 安装器版本");
    }

    private JsonNode GetJson(string url, TimeSpan timeout)
    {
        return _api is IDirectResourceApi direct
            ? direct.RequestDirect(url, timeout)
            : _api.Request(url);
    }

    /// <summary>把 Mojang 下载地址映射为 BMCLAPI 镜像；非 Mojang 地址原样返回。</summary>
    public static string MapMojangUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return url;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return url;
        var host = uri.Host.ToLowerInvariant();
        if (host is not ("piston-data.mojang.com" or "piston-meta.mojang.com" or "launcher.mojang.com" or "launchermeta.mojang.com"))
            return url;
        return BmclapiBase + uri.PathAndQuery;
    }

    private static string AddSlashSuffix(string path)
        => path.EndsWith('\\') || path.EndsWith('/') ? path : path + Path.DirectorySeparatorChar;
}
