using System.Text.Json.Serialization;

namespace PCL.Download.Servers;

/// <summary>
/// 服务端核心种类。P0 先落地原版 / Paper / Fabric，其余为后续扩展保留枚举值。
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ServerCoreKind>))]
public enum ServerCoreKind
{
    Vanilla,
    Paper,
    Purpur,
    Fabric,
    Forge,
    NeoForge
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

    /// <summary>展示名称。</summary>
    public string DisplayName => Choice.Kind switch
    {
        ServerCoreKind.Vanilla => $"原版 {Choice.MinecraftVersion}",
        ServerCoreKind.Paper => $"Paper {Choice.MinecraftVersion}" +
                                (string.IsNullOrEmpty(Choice.Build) ? "" : $" build {Choice.Build}"),
        ServerCoreKind.Purpur => $"Purpur {Choice.MinecraftVersion}" +
                                 (string.IsNullOrEmpty(Choice.Build) ? "" : $" build {Choice.Build}"),
        ServerCoreKind.Fabric => $"Fabric {Choice.MinecraftVersion}" +
                                 (string.IsNullOrEmpty(Choice.LoaderVersion) ? "" : $" loader {Choice.LoaderVersion}"),
        ServerCoreKind.Forge => $"Forge {Choice.MinecraftVersion}",
        ServerCoreKind.NeoForge => $"NeoForge {Choice.MinecraftVersion}",
        _ => Choice.Kind.ToString()
    };
}

/// <summary>服务端可选的构建 / 加载器版本。</summary>
public sealed record ServerCoreVersionOption(string Id, string DisplayName, bool IsDefault = false);

/// <summary>
/// 服务端下载 / 安装期间的可展示异常。
/// </summary>
public sealed class ServerCoreException : Exception
{
    public ServerCoreException(string message, Exception? inner = null) : base(message, inner) { }
}
