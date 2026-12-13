namespace PCL.Download.Servers;

/// <summary>服务端启动/运行期常见故障分类。</summary>
public enum ServerIssueKind
{
    None = 0,
    EulaNotAccepted,
    PortInUse,
    JavaVersionTooOld,
    OutOfMemory,
    ModLoadFailure,
    PluginLoadFailure,
    WorldLoadFailure,
}

/// <summary>一条被判定的服务端故障：标题、原始日志特征与建议动作。</summary>
public sealed record ServerIssue(ServerIssueKind Kind, string Title, string Suggestion);

/// <summary>
/// 服务端日志单行诊断：把常见的启动失败特征（EULA、端口占用、Java 版本、OOM、Mod/插件/世界加载失败）
/// 映射成可直接展示的故障说明。纯 BCL、无状态，便于单测。
/// </summary>
public static class ServerLogDiagnostics
{
    /// <summary>按单行日志判定故障；无匹配返回 null。</summary>
    public static ServerIssue? DetectLine(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var text = line.Trim();

        // EULA：服务端会直接退出，最容易误判成「闪退」
        if (Contains(text, "You need to agree to the EULA") ||
            Contains(text, "agree to the EULA in order to run the server") ||
            Contains(text, "Failed to load eula.txt"))
            return new ServerIssue(ServerIssueKind.EulaNotAccepted,
                "尚未同意 Minecraft EULA",
                "在「启动」选项卡点击「初始化服务器」或直接同意 EULA，服务器才能继续启动。");

        if (Contains(text, "Failed to bind to port") ||
            Contains(text, "Address already in use") ||
            Contains(text, "Perhaps a server is already running on that port"))
            return new ServerIssue(ServerIssueKind.PortInUse,
                "端口已被占用",
                "改「设置」里的端口，或关闭占用该端口的进程（另一个服务器 / 其他程序）。");

        if (Contains(text, "UnsupportedClassVersionError") ||
            Contains(text, "has been compiled by a more recent version of the Java Runtime") ||
            Contains(text, "class file version") ||
            Contains(text, "requires Java"))
            return new ServerIssue(ServerIssueKind.JavaVersionTooOld,
                "Java 版本过低",
                "在「设置」里换用更高版本的 Java（现代服务端通常需要 Java 21）。");

        if (Contains(text, "java.lang.OutOfMemoryError") ||
            Contains(text, "There is insufficient memory for the Java Runtime") ||
            Contains(text, "GC overhead limit exceeded"))
            return new ServerIssue(ServerIssueKind.OutOfMemory,
                "内存不足",
                "调大「设置」中的最大内存；整合包服建议 4 GB 以上，并确认系统没有其他程序占用。");

        if (Contains(text, "Failed to load mods") ||
            Contains(text, "ModResolutionException") ||
            Contains(text, "Incompatible mod set") ||
            Contains(text, "Missing or unsupported mandatory dependencies") ||
            Contains(text, "Missing dependency") && Contains(text, "mod"))
            return new ServerIssue(ServerIssueKind.ModLoadFailure,
                "Mod 加载失败",
                "查看控制台报出的 Mod 名与依赖，补齐缺失依赖或移除不兼容的 Mod。");

        if (Contains(text, "Could not load 'plugins/") ||
            Contains(text, "Error occurred while enabling") ||
            Contains(text, "Caused by: java.lang.NoClassDefFoundError: org/bukkit"))
            return new ServerIssue(ServerIssueKind.PluginLoadFailure,
                "插件加载失败",
                "确认插件与服务器核心、Minecraft 版本匹配；缺少依赖时先装依赖插件。");

        if (Contains(text, "Failed to load world") ||
            Contains(text, "is corrupted") ||
            Contains(text, "Failed to read level") ||
            Contains(text, "Error loading world"))
            return new ServerIssue(ServerIssueKind.WorldLoadFailure,
                "世界文件加载失败",
                "先备份 world 目录，再从 backups 里还原最近一次可用备份。");

        return null;
    }

    /// <summary>批量扫描若干行，返回首个命中的故障。</summary>
    public static ServerIssue? DetectFirst(IEnumerable<string?> lines)
    {
        foreach (var line in lines)
        {
            var issue = DetectLine(line);
            if (issue is not null) return issue;
        }
        return null;
    }

    private static bool Contains(string text, string keyword)
        => text.Contains(keyword, StringComparison.OrdinalIgnoreCase);
}