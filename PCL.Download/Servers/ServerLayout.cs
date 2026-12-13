using System.Text;

namespace PCL.Download.Servers;

/// <summary>服务端首次安装 / 日常启动要用到的可调参数。</summary>
public sealed record ServerLaunchSettings
{
    public int MemoryMinMb { get; init; } = 1024;
    public int MemoryMaxMb { get; init; } = 4096;
    public int Port { get; init; } = 25565;
    public string Motd { get; init; } = "A Minecraft Server";
    public bool OnlineMode { get; init; } = true;
    public string Difficulty { get; init; } = "easy";
    public int MaxPlayers { get; init; } = 20;
    public int ViewDistance { get; init; } = 10;
    public bool Pvp { get; init; } = true;
    public string LevelName { get; init; } = "world";
    public string? JavaPath { get; init; }
}

/// <summary>
/// 服务端目录布局：EULA、server.properties、启动脚本与 Java 参数。
/// </summary>
public static class ServerLayout
{
    public const string EulaFileName = "eula.txt";
    public const string PropertiesFileName = "server.properties";
    public const string StartBatFileName = "start.bat";
    public const string StartShFileName = "start.sh";
    public const string JvmArgsFileName = "user_jvm_args.txt";
    public const string DefaultJarName = "server.jar";

    /// <summary>
    /// 启动入口是否为脚本（Forge / NeoForge 1.17+ 的 run.bat / run.sh），
    /// 这类服务端不能用 <c>-jar</c> 启动，必须交给脚本拼 win_args 系统属性。
    /// </summary>
    public static bool IsScriptLauncher(string? launchTarget)
        => !string.IsNullOrWhiteSpace(launchTarget)
           && (launchTarget.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
               || launchTarget.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
               || launchTarget.EndsWith(".sh", StringComparison.OrdinalIgnoreCase));

    public static bool IsEulaAccepted(string serverDirectory)
    {
        try
        {
            var file = Path.Combine(serverDirectory, EulaFileName);
            if (!File.Exists(file)) return false;
            return File.ReadAllLines(file)
                .Select(line => line.Trim())
                .Any(line => line.StartsWith("eula=", StringComparison.OrdinalIgnoreCase)
                             && bool.TryParse(line[5..].Trim(), out var value) && value);
        }
        catch
        {
            return false;
        }
    }

    public static void WriteEula(string serverDirectory, bool accepted)
    {
        Directory.CreateDirectory(serverDirectory);
        var text = "# By changing the setting below to TRUE you are indicating your agreement to the Minecraft EULA.\n" +
                   "# https://aka.ms/MinecraftEULA\n" +
                   $"eula={(accepted ? "true" : "false")}\n";
        File.WriteAllText(Path.Combine(serverDirectory, EulaFileName), text, new UTF8Encoding(false));
    }

    public static ServerPropertiesFile EnsureServerProperties(string serverDirectory, ServerLaunchSettings settings)
    {
        var properties = ServerPropertiesFile.Load(Path.Combine(serverDirectory, PropertiesFileName));
        properties.EnsureDefaults(settings.Port, settings.Motd, settings.OnlineMode, settings.Difficulty,
            settings.MaxPlayers, settings.ViewDistance, settings.Pvp, settings.LevelName);
        properties.Save();
        return properties;
    }

    /// <summary>生成 start.bat / start.sh；已存在的脚本会被覆盖（脚本只是启动入口，不承载用户数据）。</summary>
    public static void WriteStartScripts(string serverDirectory, string jarName, ServerLaunchSettings settings)
    {
        if (IsScriptLauncher(jarName))
        {
            WriteScriptStartScripts(serverDirectory, jarName, settings);
            return;
        }

        Directory.CreateDirectory(serverDirectory);
        var java = string.IsNullOrWhiteSpace(settings.JavaPath) ? "java" : settings.JavaPath.Trim();
        var args = $"-Xms{settings.MemoryMinMb}M -Xmx{settings.MemoryMaxMb}M -Dfile.encoding=UTF-8 -Dstdout.encoding=UTF-8 -Dstderr.encoding=UTF-8 -jar \"{jarName}\" nogui";

        var bat = new StringBuilder();
        bat.AppendLine("@echo off");
        bat.AppendLine("chcp 65001 >nul");
        bat.AppendLine("cd /d \"%~dp0\"");
        bat.AppendLine("title Minecraft Server");
        bat.AppendLine($"\"{java}\" {args}");
        bat.AppendLine("echo.");
        bat.AppendLine("echo Server stopped.");
        bat.AppendLine("pause");
        File.WriteAllText(Path.Combine(serverDirectory, StartBatFileName), bat.ToString(), new UTF8Encoding(false));

        var sh = new StringBuilder();
        sh.AppendLine("#!/usr/bin/env bash");
        sh.AppendLine("cd \"$(dirname \"$0\")\"");
        sh.AppendLine($"exec \"{java}\" {args}");
        var shPath = Path.Combine(serverDirectory, StartShFileName);
        File.WriteAllText(shPath, sh.ToString(), new UTF8Encoding(false));
    }

    /// <summary>
    /// Forge / NeoForge 1.17+ 的启动脚本：内存写进 <c>user_jvm_args.txt</c>，
    /// <c>start.bat</c> / <c>start.sh</c> 只转调安装器生成的 <c>run.bat</c> / <c>run.sh</c>。
    /// </summary>
    public static void WriteScriptStartScripts(string serverDirectory, string launchScript, ServerLaunchSettings settings)
    {
        Directory.CreateDirectory(serverDirectory);
        WriteJvmArguments(serverDirectory, settings);

        var bat = new StringBuilder();
        bat.AppendLine("@echo off");
        bat.AppendLine("chcp 65001 >nul");
        bat.AppendLine("cd /d \"%~dp0\"");
        bat.AppendLine("title Minecraft Server");
        bat.AppendLine($"call \"{launchScript}\" nogui");
        bat.AppendLine("echo.");
        bat.AppendLine("echo Server stopped.");
        bat.AppendLine("pause");
        File.WriteAllText(Path.Combine(serverDirectory, StartBatFileName), bat.ToString(), new UTF8Encoding(false));

        var sh = new StringBuilder();
        sh.AppendLine("#!/usr/bin/env bash");
        sh.AppendLine("cd \"$(dirname \"$0\")\"");
        sh.AppendLine($"exec \"./{launchScript}\" nogui");
        File.WriteAllText(Path.Combine(serverDirectory, StartShFileName), sh.ToString(), new UTF8Encoding(false));
    }

    /// <summary>写入安装器读取的 <c>user_jvm_args.txt</c>；不存在时创建，存在时覆盖为当前配置。</summary>
    public static void WriteJvmArguments(string serverDirectory, ServerLaunchSettings settings)
    {
        Directory.CreateDirectory(serverDirectory);
        var text = new StringBuilder();
        text.AppendLine("# Generated by PCL-Next. Forge / NeoForge 服务端启动参数；改内存请改这里或启动器设置。");
        text.AppendLine($"-Xms{settings.MemoryMinMb}M");
        text.AppendLine($"-Xmx{settings.MemoryMaxMb}M");
        text.AppendLine("-Dfile.encoding=UTF-8");
        text.AppendLine("-Dstdout.encoding=UTF-8");
        text.AppendLine("-Dstderr.encoding=UTF-8");
        File.WriteAllText(Path.Combine(serverDirectory, JvmArgsFileName), text.ToString(), new UTF8Encoding(false));
    }

    /// <summary>
    /// 解析 run.bat / run.sh 里的 <c>@参数</c>（user_jvm_args.txt + win_args.txt），
    /// 直接交给 java 执行。
    /// <para>
    /// 不能走 <c>cmd /c run.bat</c>：Forge 生成的 run.bat 末尾带 <c>pause</c>，
    /// 重定向 stdin 时它会一直等输入，初始化与停止都会被卡住。
    /// </para>
    /// 解析失败返回 null，调用方回退到脚本方式。
    /// </summary>
    public static IReadOnlyList<string>? TryReadScriptArguments(string serverDirectory, string launchScript)
    {
        var path = Path.Combine(serverDirectory, launchScript);
        if (!File.Exists(path)) return null;

        string? line;
        try
        {
            line = File.ReadLines(path)
                .FirstOrDefault(l => l.Contains("win_args.txt", StringComparison.OrdinalIgnoreCase)
                                     || l.Contains("args.txt", StringComparison.OrdinalIgnoreCase)
                                     && l.Contains('@'));
        }
        catch (IOException)
        {
            return null;
        }
        if (line is null) return null;

        var args = new List<string>();
        foreach (var token in line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
        {
            var value = token.Trim('"');
            if (value.StartsWith('@')) args.Add(value);
        }

        if (!args.Any(a => a.EndsWith("args.txt", StringComparison.OrdinalIgnoreCase))) return null;
        if (!args.Any(a => a.EndsWith("win_args.txt", StringComparison.OrdinalIgnoreCase))) return null;
        args.Add("nogui");
        return args;
    }

    /// <summary>构造启动参数（不含 java.exe 本身）。</summary>
    public static IReadOnlyList<string> BuildJavaArguments(ServerLaunchSettings settings, string jarName)
        =>
        [
            $"-Xms{settings.MemoryMinMb}M",
            $"-Xmx{settings.MemoryMaxMb}M",
            "-Dfile.encoding=UTF-8",
            "-Dstdout.encoding=UTF-8",
            "-Dstderr.encoding=UTF-8",
            "-jar",
            jarName,
            "nogui"
        ];

    /// <summary>读取已有 server.properties 并映射为启动参数。</summary>
    public static ServerLaunchSettings ReadSettings(string serverDirectory, ServerLaunchSettings fallback)
    {
        var properties = ServerPropertiesFile.Load(Path.Combine(serverDirectory, PropertiesFileName));
        return fallback with
        {
            Port = properties.GetInt("server-port", fallback.Port),
            Motd = properties.Get("motd") ?? fallback.Motd,
            OnlineMode = properties.GetBool("online-mode", fallback.OnlineMode),
            Difficulty = properties.Get("difficulty") ?? fallback.Difficulty,
            MaxPlayers = properties.GetInt("max-players", fallback.MaxPlayers),
            ViewDistance = properties.GetInt("view-distance", fallback.ViewDistance),
            Pvp = properties.GetBool("pvp", fallback.Pvp),
            LevelName = properties.Get("level-name") ?? fallback.LevelName
        };
    }

    public static string GetWorldDirectory(string serverDirectory, string levelName)
        => Path.Combine(serverDirectory, string.IsNullOrWhiteSpace(levelName) ? "world" : levelName);
}
