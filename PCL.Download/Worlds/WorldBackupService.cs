using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;

namespace PCL.Download.Worlds;

/// <summary>备份 / 还原过程的进度信息。</summary>
public sealed class WorldBackupProgress
{
    public string Stage { get; init; } = "";
    public long Done { get; init; }
    public long Total { get; init; }
    public double Percent => Total > 0 ? Math.Min(100d, Done * 100d / Total) : 0d;
}

/// <summary>一份世界备份（zip）的摘要。</summary>
public sealed class WorldBackupInfo
{
    public string FilePath { get; init; } = "";
    public string FileName { get; init; } = "";
    public DateTime CreatedAt { get; init; }
    public long SizeBytes { get; init; }
    /// <summary>zip 内文件数；-1 表示压缩包损坏或无法读取。</summary>
    public int EntryCount { get; init; }
    public long UncompressedBytes { get; init; }
    public bool IsPreRestore { get; init; }
}

/// <summary>一次还原的结果。</summary>
public sealed class WorldRestoreResult
{
    public string BackupPath { get; init; } = "";
    public string WorldDirectory { get; init; } = "";
    public int RestoredFiles { get; init; }
    public WorldBackupInfo? PreRestoreBackup { get; init; }
    public List<string> Warnings { get; } = [];
}

/// <summary>
/// Java 版存档级别的 zip 备份与还原。
/// 备份存放在实例版本目录的 <c>backups/worlds/&lt;存档文件夹名&gt;/</c> 下，
/// 不放进存档目录本身，避免被游戏或后续备份再次打包。
/// </summary>
public static class WorldBackupService
{
    /// <summary>根据实例版本目录与存档文件夹名得到该存档的备份目录。</summary>
    public static string GetBackupDirectory(string versionFolder, string worldFolderName)
    {
        if (string.IsNullOrWhiteSpace(versionFolder))
            return "";
        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string((string.IsNullOrWhiteSpace(worldFolderName) ? "world" : worldFolderName)
            .Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
        return Path.Combine(versionFolder, "backups", "worlds", safe);
    }

    /// <summary>创建一份备份；<paramref name="preRestore"/> 为 true 时文件名带 pre-restore 前缀。</summary>
    public static WorldBackupInfo CreateBackup(
        string worldDirectory,
        string backupDirectory,
        bool preRestore = false,
        CancellationToken cancellationToken = default,
        IProgress<WorldBackupProgress>? progress = null)
    {
        var world = NormalizeDirectory(worldDirectory);
        if (!Directory.Exists(world))
            throw new DirectoryNotFoundException("存档目录不存在：" + world);
        EnsureNotLocked(world);

        Directory.CreateDirectory(backupDirectory);
        var prefix = preRestore ? "pre-restore" : "backup";
        var baseName = $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}";
        var fileName = baseName + ".zip";
        var index = 2;
        while (File.Exists(Path.Combine(backupDirectory, fileName)))
            fileName = $"{baseName}-{index++}.zip";
        var target = Path.Combine(backupDirectory, fileName);
        var temp = target + ".tmp";

        var files = CollectFiles(world);
        var totalBytes = files.Sum(item => item.Length);
        long done = 0;
        long lastReported = -1;
        progress?.Report(new WorldBackupProgress { Stage = "正在创建备份", Done = 0, Total = totalBytes });

        try
        {
            using (var archive = ZipFile.Open(temp, ZipArchiveMode.Create))
            {
                foreach (var (fullPath, entryName, length) in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
                    try
                    {
                        var stamp = File.GetLastWriteTime(fullPath);
                        if (stamp.Year is >= 1980 and <= 2107)
                            entry.LastWriteTime = new DateTimeOffset(stamp);
                    }
                    catch (Exception)
                    {
                        // 个别文件时间戳异常时忽略，不影响内容备份
                    }

                    using var source = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    using var destination = entry.Open();
                    var buffer = new byte[81920];
                    int read;
                    while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        destination.Write(buffer, 0, read);
                        done += read;
                        if (done - lastReported >= 1024 * 1024)
                        {
                            lastReported = done;
                            progress?.Report(new WorldBackupProgress { Stage = "正在创建备份", Done = done, Total = totalBytes });
                        }
                    }
                    if (done - lastReported >= 81920)
                    {
                        lastReported = done;
                        progress?.Report(new WorldBackupProgress { Stage = "正在创建备份", Done = done, Total = totalBytes });
                    }
                }
            }

            File.Move(temp, target);
            progress?.Report(new WorldBackupProgress { Stage = "备份完成", Done = totalBytes, Total = totalBytes });
            return BuildInfo(target, files.Count, totalBytes);
        }
        catch
        {
            try
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
            catch (Exception)
            {
            }
            throw;
        }
    }

    /// <summary>列出备份目录中的全部 zip，按创建时间倒序；损坏的 zip 也会列出并标记 EntryCount = -1。</summary>
    public static List<WorldBackupInfo> ListBackups(string backupDirectory)
    {
        var result = new List<WorldBackupInfo>();
        if (string.IsNullOrWhiteSpace(backupDirectory) || !Directory.Exists(backupDirectory))
            return result;

        foreach (var path in Directory.EnumerateFiles(backupDirectory, "*.zip"))
        {
            try
            {
                var file = new FileInfo(path);
                var info = BuildInfo(path, 0, 0);
                try
                {
                    using var archive = ZipFile.OpenRead(path);
                    long uncompressed = 0;
                    foreach (var entry in archive.Entries)
                        uncompressed += entry.Length;
                    info = new WorldBackupInfo
                    {
                        FilePath = path,
                        FileName = file.Name,
                        CreatedAt = file.LastWriteTime,
                        SizeBytes = file.Length,
                        EntryCount = archive.Entries.Count,
                        UncompressedBytes = uncompressed,
                        IsPreRestore = file.Name.StartsWith("pre-restore-", StringComparison.OrdinalIgnoreCase)
                    };
                }
                catch (Exception)
                {
                    info = new WorldBackupInfo
                    {
                        FilePath = path,
                        FileName = file.Name,
                        CreatedAt = file.LastWriteTime,
                        SizeBytes = file.Length,
                        EntryCount = -1,
                        UncompressedBytes = 0,
                        IsPreRestore = file.Name.StartsWith("pre-restore-", StringComparison.OrdinalIgnoreCase)
                    };
                }
                result.Add(info);
            }
            catch (Exception)
            {
                // 枚举期间文件被删除 / 无权限访问时跳过
            }
        }
        return result.OrderByDescending(item => item.CreatedAt).ThenByDescending(item => item.FileName, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// 用备份 zip 还原存档。默认在替换前自动创建一份 pre-restore 兜底备份；
    /// 解压到同级的临时目录后再整体替换，替换失败会回滚原目录。
    /// </summary>
    public static WorldRestoreResult RestoreBackup(
        string backupPath,
        string worldDirectory,
        string backupDirectory,
        bool makePreRestoreBackup = true,
        CancellationToken cancellationToken = default,
        IProgress<WorldBackupProgress>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(backupPath) || !File.Exists(backupPath))
            throw new FileNotFoundException("备份文件不存在。", backupPath);

        var world = NormalizeDirectory(worldDirectory);
        var parent = Path.GetDirectoryName(world);
        if (string.IsNullOrWhiteSpace(parent))
            throw new InvalidOperationException("存档目录路径无效：" + worldDirectory);
        Directory.CreateDirectory(parent);
        if (Directory.Exists(world))
            EnsureNotLocked(world);

        List<ZipArchiveEntry> entries;
        using (var check = ZipFile.OpenRead(backupPath))
        {
            entries = check.Entries.ToList();
            foreach (var entry in entries)
                ValidateEntryName(entry.FullName);
        }
        if (entries.Count == 0)
            throw new InvalidDataException("备份文件是空的，无法还原。");

        WorldBackupInfo? preBackup = null;
        if (makePreRestoreBackup && Directory.Exists(world) && !string.IsNullOrWhiteSpace(backupDirectory))
        {
            progress?.Report(new WorldBackupProgress { Stage = "正在创建还原前兜底备份", Done = 0, Total = 1 });
            preBackup = CreateBackup(world, backupDirectory, preRestore: true, cancellationToken, progress);
        }

        var tempDir = Path.Combine(parent, "." + Path.GetFileName(world) + ".restore-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(tempDir);
        var warnings = new List<string>();
        try
        {
            var totalBytes = entries.Where(e => !IsDirectoryEntry(e)).Sum(e => e.Length);
            long done = 0;
            long lastReported = -1;
            progress?.Report(new WorldBackupProgress { Stage = "正在解压备份", Done = 0, Total = totalBytes });
            int fileCount = 0;

            using (var archive = ZipFile.OpenRead(backupPath))
            {
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var relative = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
                    var full = Path.GetFullPath(Path.Combine(tempDir, relative));
                    if (!IsUnderRoot(tempDir, full))
                        throw new InvalidDataException("备份包含非法路径：" + entry.FullName);

                    if (IsDirectoryEntry(entry))
                    {
                        Directory.CreateDirectory(full);
                        continue;
                    }
                    var folder = Path.GetDirectoryName(full);
                    if (!string.IsNullOrEmpty(folder))
                        Directory.CreateDirectory(folder);
                    using var input = entry.Open();
                    using var output = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None);
                    var buffer = new byte[81920];
                    int read;
                    while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        output.Write(buffer, 0, read);
                        done += read;
                        if (done - lastReported >= 1024 * 1024)
                        {
                            lastReported = done;
                            progress?.Report(new WorldBackupProgress { Stage = "正在解压备份", Done = done, Total = totalBytes });
                        }
                    }
                    fileCount++;
                }
            }

            progress?.Report(new WorldBackupProgress { Stage = "正在替换存档目录", Done = totalBytes, Total = totalBytes });
            string? oldDir = null;
            if (Directory.Exists(world))
            {
                oldDir = Path.Combine(parent, "." + Path.GetFileName(world) + ".old-" + Guid.NewGuid().ToString("n")[..8]);
                Directory.Move(world, oldDir);
            }
            try
            {
                Directory.Move(tempDir, world);
            }
            catch
            {
                if (oldDir is not null && !Directory.Exists(world) && Directory.Exists(oldDir))
                {
                    try { Directory.Move(oldDir, world); }
                    catch (Exception rollbackError)
                    {
                        warnings.Add("自动回滚原目录失败：" + rollbackError.Message);
                    }
                }
                throw;
            }
            if (oldDir is not null)
            {
                try
                {
                    Directory.Delete(oldDir, recursive: true);
                }
                catch (Exception ex)
                {
                    warnings.Add("旧存档目录未能删除，可稍后手动清理：" + oldDir + "（" + ex.Message + "）");
                }
            }

            progress?.Report(new WorldBackupProgress { Stage = "还原完成", Done = totalBytes, Total = totalBytes });
            var result = new WorldRestoreResult
            {
                BackupPath = backupPath,
                WorldDirectory = world,
                RestoredFiles = fileCount,
                PreRestoreBackup = preBackup
            };
            result.Warnings.AddRange(warnings);
            return result;
        }
        catch
        {
            try
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
            }
            catch (Exception)
            {
            }
            throw;
        }
    }

    /// <summary>删除一份备份文件。</summary>
    public static void DeleteBackup(string backupPath)
    {
        if (!string.IsNullOrWhiteSpace(backupPath) && File.Exists(backupPath))
            File.Delete(backupPath);
    }

    private static WorldBackupInfo BuildInfo(string path, int count, long uncompressed)
    {
        var file = new FileInfo(path);
        return new WorldBackupInfo
        {
            FilePath = path,
            FileName = file.Name,
            CreatedAt = file.LastWriteTime,
            SizeBytes = file.Length,
            EntryCount = count,
            UncompressedBytes = uncompressed,
            IsPreRestore = file.Name.StartsWith("pre-restore-", StringComparison.OrdinalIgnoreCase)
        };
    }

    private static List<(string FullPath, string EntryName, long Length)> CollectFiles(string root)
    {
        var list = new List<(string, string, long)>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(file);
            if (string.Equals(name, "session.lock", StringComparison.OrdinalIgnoreCase))
                continue;
            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');
            if (relative.StartsWith("../", StringComparison.Ordinal) || relative == "..")
                continue;
            long length = 0;
            try { length = new FileInfo(file).Length; }
            catch (Exception) { }
            list.Add((file, relative, length));
        }
        list.Sort((a, b) => StringComparer.Ordinal.Compare(a.Item2, b.Item2));
        return list;
    }

    private static string NormalizeDirectory(string path)
        => Path.GetFullPath(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

    private static void EnsureNotLocked(string worldDirectory)
    {
        var sessionLock = Path.Combine(worldDirectory, "session.lock");
        if (!File.Exists(sessionLock))
            return;
        try
        {
            using var stream = new FileStream(sessionLock, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new InvalidOperationException("存档正被游戏占用（session.lock 被锁定），请先完全退出游戏。");
        }
        catch (UnauthorizedAccessException)
        {
            throw new InvalidOperationException("没有权限访问该存档目录。");
        }
    }

    private static bool IsDirectoryEntry(ZipArchiveEntry entry)
        => entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\') || entry.Length == 0 && string.IsNullOrEmpty(Path.GetFileName(entry.FullName));

    private static void ValidateEntryName(string name)
    {
        if (string.IsNullOrEmpty(name))
            throw new InvalidDataException("备份包含空的路径条目。");
        var normalized = name.Replace('\\', '/');
        if (normalized.StartsWith('/') || normalized.Contains(':') || Path.IsPathRooted(name))
            throw new InvalidDataException("备份包含非法路径：" + name);
        foreach (var segment in normalized.Split('/'))
            if (segment == "..")
                throw new InvalidDataException("备份包含非法路径：" + name);
    }

    private static bool IsUnderRoot(string root, string path)
    {
        var normalizedRoot = Path.GetFullPath(root);
        if (!normalizedRoot.EndsWith(Path.DirectorySeparatorChar))
            normalizedRoot += Path.DirectorySeparatorChar;
        return path.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
    }
}