using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using PCL.Download.Worlds.Nbt;

namespace PCL.Download.Worlds;

/// <summary>一个存档的摘要信息，供存档列表展示。</summary>
public sealed class WorldSummary
{
    /// <summary>存档文件夹的完整路径。</summary>
    public string Directory { get; init; } = "";

    /// <summary>存档文件夹名（saves 下的目录名）。</summary>
    public string FolderName { get; init; } = "";

    /// <summary>level.dat 里的存档名；读取失败时退化为文件夹名。</summary>
    public string LevelName { get; set; } = "";

    /// <summary>创建该存档的 MC 版本，如 <c>1.20.1</c>；读取不到时为空。</summary>
    public string VersionName { get; set; } = "";

    /// <summary>level.dat 的 DataVersion；0 表示未读取到。</summary>
    public int DataVersion { get; set; }

    /// <summary>最后游玩时间，Unix 毫秒；0 表示未读取到。</summary>
    public long LastPlayed { get; set; }

    /// <summary>整个存档目录的体积（字节）。</summary>
    public long SizeBytes { get; set; }

    /// <summary>level.dat 中内嵌的 PNG 图标（base64 解码后）；没有则为 null。</summary>
    public byte[]? IconPng { get; set; }

    /// <summary>level.dat 是否读取成功。</summary>
    public bool IsValid { get; set; }

    /// <summary>读取失败的原因。</summary>
    public string? Error { get; set; }

    /// <summary>目录的最后写入时间，用作没有 LastPlayed 时的排序依据。</summary>
    public DateTime DirectoryWriteTime { get; init; }

    /// <summary>最后游玩时间（本地时区）；没有记录时为 null。</summary>
    public DateTime? LastPlayedLocal =>
        LastPlayed > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(LastPlayed).LocalDateTime : null;

    /// <summary>用于展示的名称。</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(LevelName) ? FolderName : LevelName;

    /// <summary>排序键：优先用 LastPlayed，缺失时退回目录写入时间。</summary>
    public long SortKey => LastPlayed > 0
        ? LastPlayed
        : new DateTimeOffset(DirectoryWriteTime == default ? DateTime.Now : DirectoryWriteTime).ToUnixTimeMilliseconds();
}

/// <summary>枚举 <c>saves</c> 目录并读取每个存档的 <c>level.dat</c>。</summary>
public static class WorldCatalog
{
    /// <summary>列出存档目录下的所有存档，按最后游玩时间倒序；目录不存在时返回空列表。</summary>
    public static IReadOnlyList<WorldSummary> List(string savesDirectory, CancellationToken cancellationToken = default)
    {
        var result = new List<WorldSummary>();
        if (string.IsNullOrWhiteSpace(savesDirectory) || !Directory.Exists(savesDirectory))
            return result;

        foreach (var directory in Directory.EnumerateDirectories(savesDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            result.Add(Read(directory, cancellationToken));
        }
        return result.OrderByDescending(summary => summary.SortKey).ToList();
    }

    /// <summary>读取单个存档的摘要；缺少或损坏 level.dat 时返回 <see cref="WorldSummary.IsValid"/> 为 false 的结果。</summary>
    public static WorldSummary Read(string worldDirectory, CancellationToken cancellationToken = default)
    {
        var trimmed = worldDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var summary = new WorldSummary
        {
            Directory = trimmed,
            FolderName = Path.GetFileName(trimmed),
            DirectoryWriteTime = Directory.Exists(trimmed) ? Directory.GetLastWriteTime(trimmed) : default
        };

        var levelDat = Path.Combine(trimmed, "level.dat");
        if (!File.Exists(levelDat))
        {
            summary.IsValid = false;
            summary.Error = "缺少 level.dat";
            return summary;
        }

        try
        {
            var root = NbtIO.ReadFile(levelDat, true);
            var data = root.Get<NbtCompound>("Data") ?? root;
            summary.LevelName = data.GetString("LevelName") ?? summary.FolderName;
            if (data.Get<NbtCompound>("Version") is { } version)
                summary.VersionName = version.GetString("Name") ?? "";
            if (data.Get("DataVersion") is NbtInt dataVersion)
                summary.DataVersion = dataVersion.Value;
            if (data.Get("LastPlayed") is NbtLong lastPlayed)
                summary.LastPlayed = lastPlayed.Value;
            if (data.GetString("Icon") is { Length: > 0 } icon)
            {
                try
                {
                    summary.IconPng = Convert.FromBase64String(icon);
                }
                catch (FormatException)
                {
                    summary.IconPng = null;
                }
            }
            summary.IsValid = true;
        }
        catch (Exception ex)
        {
            summary.IsValid = false;
            summary.LevelName = summary.FolderName;
            summary.Error = ex.Message;
        }

        summary.SizeBytes = GetDirectorySize(trimmed, cancellationToken);
        return summary;
    }

    /// <summary>递归统计目录体积；读不到的个别文件会被跳过。</summary>
    public static long GetDirectorySize(string directory, CancellationToken cancellationToken = default)
    {
        long total = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
        return total;
    }
}
