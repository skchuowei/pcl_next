using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PCL.Core.Link;

namespace PCL.NextLink;

/// <summary>
/// NextLink 本机配置（默认联机方式、本地端口、直连兜底等）。
/// 落在 <c>&lt;workdir&gt;\NextLink\config.json</c>；默认 workdir 是 <c>%APPDATA%\PCL</c>，
/// 与启动器共用同一份 EasyTier 安装，不重复下载。
/// </summary>
public sealed class NextLinkConfig
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public int Schema { get; set; } = 1;

    /// <summary>默认联机方式 id（next / ce / terracotta）；首次为 next。</summary>
    public string Mode { get; set; } = "next";

    /// <summary>加入时本地监听端口（默认 25565；被占用时自动顺延）。</summary>
    public int LocalPort { get; set; } = 25565;

    /// <summary>加入等待房主的超时秒数。</summary>
    public int WaitSeconds { get; set; } = 60;

    /// <summary>默认直连兜底地址（ip:port，可空）。</summary>
    public string Direct { get; set; } = "";

    /// <summary>房主在 overlay 里的固定地址前缀（默认 pcl-next 的 10.114.114.114）。</summary>
    public string OverlayIp { get; set; } = "10.114.114.114";

    /// <summary>默认 workdir：%APPDATA%\PCL（与 pcl-next 的 PCL 目录一致）。</summary>
    public static string DefaultWorkDir
    {
        get
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(appData))
                appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config");
            return Path.Combine(appData, "PCL");
        }
    }

    public static string ConfigPath(string workDir) => Path.Combine(workDir, "NextLink", "config.json");

    /// <summary>读取配置；文件缺失或损坏时返回默认配置（不抛异常）。</summary>
    public static NextLinkConfig Load(string workDir)
    {
        string path = ConfigPath(workDir);
        if (!File.Exists(path)) return new NextLinkConfig();
        try
        {
            NextLinkConfig? loaded = JsonSerializer.Deserialize<NextLinkConfig>(File.ReadAllText(path), JsonOptions);
            if (loaded is null) return new NextLinkConfig();
            if (loaded.LocalPort is < 1 or > 65535) loaded.LocalPort = 25565;
            if (loaded.WaitSeconds is < 5 or > 600) loaded.WaitSeconds = 60;
            if (!PclLinkModes.TryParse(loaded.Mode, out _)) loaded.Mode = "next";
            if (string.IsNullOrWhiteSpace(loaded.OverlayIp)) loaded.OverlayIp = "10.114.114.114";
            return loaded;
        }
        catch
        {
            return new NextLinkConfig();
        }
    }

    public void Save(string workDir)
    {
        string path = ConfigPath(workDir);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions), new UTF8Encoding(false));
    }

    /// <summary>解析当前配置里的联机方式（不合法时回退 next）。</summary>
    public PclLinkMode ResolveMode() => PclLinkModes.TryParse(Mode, out PclLinkMode mode) ? mode : PclLinkMode.Next;
}