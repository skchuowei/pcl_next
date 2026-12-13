using System.Text.Json.Serialization;

namespace PCL.Download.Servers;

/// <summary>
/// 服务端核心种类。P0 落地原版 / Paper / Purpur / Folia / Fabric / Forge / NeoForge。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ServerCoreKind>))]
public enum ServerCoreKind
{
    Vanilla,
    Paper,
    Purpur,
    Fabric,
    Forge,
    NeoForge,
    Folia
}

/// <summary>
/// 一次服务端下载选择：核心 + Minecraft 版本 + 可选的构建号 / 加载器版本。
/// </summary>
public sealed record ServerCoreChoice(
    ServerCoreKind Kind,
    string MinecraftVersion,
    string? LoaderVersion = null,
    string? Build = null);

/// <summary>
/// 需要下载的一个服务端文件。
/// </summary>
public sealed record ServerCoreFile
{
    /// <summary>候选下载地址，按优先级排列。</summary>
    public required IReadOnlyList<string> Sources { get; init; }

    /// <summary>保存到的绝对路径。</summary>
    public required string LocalPath { get; init; }

    /// <summary>SHA1（40 位）。</summary>
    public string? Sha1 { get; init; }

    /// <summary>SHA256（64 位）。</summary>
    public string? Sha256 { get; init; }

    /// <summary>文件大小；未知时为 -1。</summary>
    public long Size { get; init; } = -1;

    /// <summary>是否要求为合法 JSON。</summary>
    public bool IsJson { get; init; }
}

/// <summary>
/// 服务端安装计划：GUI 负责下载 <see cref="Files"/>，随后调用 <see cref="ServerLayout"/> 写入配置。
/// </summary>
public sealed record ServerCorePlan
{
    public required ServerCoreChoice Choice { get; init; }

    /// <summary>服务端目录（以 \ 结尾）。</summary>
    public required string TargetDirectory { get; init; }

    /// <summary>主 jar 文件名，例如 server.jar / paper-1.21.8-60.jar。</summary>
    public required string JarName { get; init; }

    /// <summary>需要下载的文件。</summary>
    public required IReadOnlyList<ServerCoreFile> Files { get; init; }

    /// <summary>启动主类的参数是否需要额外处理（Forge 安装器为 true）。</summary>
    public bool NeedsInstaller { get; init; }

    /// <summary>Forge / NeoForge 的安装器执行计划；其余核心为 null。</summary>
    public ServerInstallerSpec? Installer { get; init; }

    /// <summary>展示名称。</summary>
    public string DisplayName => Choice.Kind switch
    {
        ServerCoreKind.Vanilla => $"原版 {Choice.MinecraftVersion}",
        ServerCoreKind.Paper => $"Paper {Choice.MinecraftVersion}" +
                                (string.IsNullOrEmpty(Choice.Build) ? "" : $" build {Choice.Build}"),
        ServerCoreKind.Purpur => $"Purpur {Choice.MinecraftVersion}" +
                                 (string.IsNullOrEmpty(Choice.Build) ? "" : $" build {Choice.Build}"),
        ServerCoreKind.Folia => $"Folia {Choice.MinecraftVersion}" +
                                (string.IsNullOrEmpty(Choice.Build) ? "" : $" build {Choice.Build}"),
        ServerCoreKind.Fabric => $"Fabric {Choice.MinecraftVersion}" +
                                 (string.IsNullOrEmpty(Choice.LoaderVersion) ? "" : $" loader {Choice.LoaderVersion}"),
        ServerCoreKind.Forge => $"Forge {Choice.MinecraftVersion}" +
                                (string.IsNullOrEmpty(Choice.LoaderVersion) ? "" : $" {Choice.LoaderVersion}"),
        ServerCoreKind.NeoForge => $"NeoForge {Choice.MinecraftVersion}" +
                                   (string.IsNullOrEmpty(Choice.LoaderVersion) ? "" : $" {Choice.LoaderVersion}"),
        _ => Choice.Kind.ToString()
    };
}

/// <summary>
/// Forge / NeoForge 服务端安装器：下载完成后在服务端目录内执行
/// <c>java -jar &lt;installer&gt; --installServer</c>，由安装器生成 libraries / run.bat。
/// </summary>
public sealed record ServerInstallerSpec
{
    /// <summary>安装器 jar 在服务端目录内的文件名（仅文件名，不含路径）。</summary>
    public required string InstallerFileName { get; init; }

    /// <summary>安装器参数；默认只做服务端安装。</summary>
    public IReadOnlyList<string> Arguments { get; init; } = ["--installServer"];

    /// <summary>安装器最长执行时间。</summary>
    public int TimeoutSeconds { get; init; } = 900;

    /// <summary>
    /// 可选的 Maven 镜像（installer 的 <c>--mirror</c>）。NeoForge 官方 maven 在国内常连不上，
    /// 这里指向 BMCLAPI 镜像；镜像失败时安装器会自动退回官方源再试一次。
    /// </summary>
    public string? MirrorUrl { get; init; }
}

/// <summary>安装器跑完后的产物探测结果。</summary>
/// <param name="JarName">最终启动入口：jar 文件名，或 run.bat 这类脚本文件名。</param>
/// <param name="IsScriptLauncher">true 表示通过 run.bat / run.sh 启动（Forge 1.17+）。</param>
public sealed record ServerInstallResult(string JarName, bool IsScriptLauncher);

/// <summary>服务端可选的构建 / 加载器版本。</summary>
public sealed record ServerCoreVersionOption(string Id, string DisplayName, bool IsDefault = false);

/// <summary>
/// 服务端下载 / 安装期间的可展示异常。
/// </summary>
public sealed class ServerCoreException : Exception
{
    public ServerCoreException(string message, Exception? inner = null) : base(message, inner) { }
}
