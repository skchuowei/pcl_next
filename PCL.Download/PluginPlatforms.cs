using PCL.Download.Servers;

namespace PCL.Download;

/// <summary>
/// 服务端插件平台。与 <see cref="ModLoaders"/> 分开维护：插件没有 Forge/Fabric 那套加载器语义，
/// 强行复用 ModLoaders 会让 CurseForge 的 modLoaderType 与 Modrinth 的 categories 混在一起。
/// <para>
/// 后端（Bukkit 系）插件装到 <c>plugins\</c> 能被 Paper/Purpur/Folia 加载；
/// 代理（BungeeCord 系）插件只能装到代理端，不能装到 Paper 后端。
/// </para>
/// </summary>
[Flags]
public enum PluginPlatforms
{
    None = 0,
    Bukkit = 1 << 0,
    Spigot = 1 << 1,
    Paper = 1 << 2,
    Purpur = 1 << 3,
    Folia = 1 << 4,
    Sponge = 1 << 5,
    BungeeCord = 1 << 6,
    Waterfall = 1 << 7,
    Velocity = 1 << 8,

    /// <summary>Bukkit 系后端平台。</summary>
    Backend = Bukkit | Spigot | Paper | Purpur | Folia,

    /// <summary>代理端平台。</summary>
    Proxy = BungeeCord | Waterfall | Velocity,

    /// <summary>全部平台。</summary>
    All = Backend | Sponge | Proxy
}

/// <summary><see cref="PluginPlatforms"/> 的 Modrinth 类别映射与展示名。</summary>
public static class PluginPlatformsExtensions
{
    /// <summary>所有单值平台，按展示顺序排列。</summary>
    public static readonly IReadOnlyList<PluginPlatforms> SinglePlatforms =
    [
        PluginPlatforms.Bukkit,
        PluginPlatforms.Spigot,
        PluginPlatforms.Paper,
        PluginPlatforms.Purpur,
        PluginPlatforms.Folia,
        PluginPlatforms.Sponge,
        PluginPlatforms.BungeeCord,
        PluginPlatforms.Waterfall,
        PluginPlatforms.Velocity
    ];

    /// <summary>转换为 Modrinth 的 categories 取值；None 或组合值返回 null。</summary>
    public static string? ToModrinthCategory(this PluginPlatforms platform) => platform switch
    {
        PluginPlatforms.Bukkit => "bukkit",
        PluginPlatforms.Spigot => "spigot",
        PluginPlatforms.Paper => "paper",
        PluginPlatforms.Purpur => "purpur",
        PluginPlatforms.Folia => "folia",
        PluginPlatforms.Sponge => "sponge",
        PluginPlatforms.BungeeCord => "bungeecord",
        PluginPlatforms.Waterfall => "waterfall",
        PluginPlatforms.Velocity => "velocity",
        _ => null
    };

    /// <summary>展开为若干 Modrinth categories（组合值按位拆开）。</summary>
    public static IReadOnlyList<string> ToModrinthCategories(this PluginPlatforms platforms)
    {
        var result = new List<string>();
        foreach (var platform in SinglePlatforms)
        {
            if (!platforms.HasFlagF(platform)) continue;
            var category = platform.ToModrinthCategory();
            if (category is not null) result.Add(category);
        }
        return result;
    }

    /// <summary>界面展示名。</summary>
    public static string ToDisplayName(this PluginPlatforms platform) => platform switch
    {
        PluginPlatforms.Bukkit => "Bukkit",
        PluginPlatforms.Spigot => "Spigot",
        PluginPlatforms.Paper => "Paper",
        PluginPlatforms.Purpur => "Purpur",
        PluginPlatforms.Folia => "Folia",
        PluginPlatforms.Sponge => "Sponge",
        PluginPlatforms.BungeeCord => "BungeeCord",
        PluginPlatforms.Waterfall => "Waterfall",
        PluginPlatforms.Velocity => "Velocity",
        PluginPlatforms.None => "全部",
        _ => platform.ToString()
    };

    /// <summary>
    /// 由服务端核心推断其插件平台（下载插件时给请求做默认筛选）。
    /// 原版没有插件体系，返回 <see cref="PluginPlatforms.None"/>。
    /// </summary>
    public static PluginPlatforms ForServerCore(ServerCoreKind kind) => kind switch
    {
        ServerCoreKind.Paper => PluginPlatforms.Paper | PluginPlatforms.Spigot | PluginPlatforms.Bukkit,
        ServerCoreKind.Purpur => PluginPlatforms.Purpur | PluginPlatforms.Paper | PluginPlatforms.Spigot | PluginPlatforms.Bukkit,
        ServerCoreKind.Folia => PluginPlatforms.Folia | PluginPlatforms.Paper | PluginPlatforms.Spigot | PluginPlatforms.Bukkit,
        _ => PluginPlatforms.None
    };

    /// <summary>
    /// 由 Modrinth 单个 loader 名反推插件平台；非插件 loader 返回 <see cref="PluginPlatforms.None"/>。
    /// 与 <see cref="ToModrinthCategory"/> 互为逆映射。
    /// </summary>
    public static PluginPlatforms FromModrinthLoader(string? loader) => (loader ?? "").Trim().ToLowerInvariant() switch
    {
        "bukkit" => PluginPlatforms.Bukkit,
        "spigot" => PluginPlatforms.Spigot,
        "paper" => PluginPlatforms.Paper,
        "purpur" => PluginPlatforms.Purpur,
        "folia" => PluginPlatforms.Folia,
        "sponge" => PluginPlatforms.Sponge,
        "bungeecord" => PluginPlatforms.BungeeCord,
        "waterfall" => PluginPlatforms.Waterfall,
        "velocity" => PluginPlatforms.Velocity,
        _ => PluginPlatforms.None
    };

    /// <summary>
    /// 由 Modrinth 的 loaders 数组聚合插件平台位；没有任何插件 loader 时返回 <see cref="PluginPlatforms.None"/>。
    /// </summary>
    public static PluginPlatforms FromModrinthLoaders(IEnumerable<string?>? loaders)
    {
        var result = PluginPlatforms.None;
        if (loaders is null) return result;
        foreach (var loader in loaders) result |= FromModrinthLoader(loader);
        return result;
    }
}