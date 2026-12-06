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
    public const string DefaultJarName = "server.jar";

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
