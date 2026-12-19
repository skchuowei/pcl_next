using System.IO.Compression;

namespace PCL.Download.Servers;

/// <summary>服务器 backups 目录里的一个世界备份。</summary>
public sealed record ServerBackupEntry(string FilePath, string FileName, DateTime CreatedAt, long Size);

/// <summary>
/// 世界备份的打包、列举、还原与删除。
/// <para>
/// 备份统一落在 <c>&lt;服务器目录&gt;\backups\*.zip</c>，压缩包内**不含**顶层目录
/// （<c>includeBaseDirectory: false</c>），因此解压目标直接就是世界目录。
/// 还原前会把现有世界再备份一份（<c>before-restore-时间戳.zip</c>），避免还原即失去当前存档。
/// </para>
/// </summary>
public static class ServerBackups
{
    public const string FolderName = "backups";
    public const string BeforeRestoreLabel = "before-restore";

    public static string GetFolder(string serverPath) => Path.Combine(serverPath, FolderName);

    /// <summary>列举备份，按时间从新到旧。</summary>
    public static IReadOnlyList<ServerBackupEntry> List(string serverPath)
    {
        var folder = GetFolder(serverPath);
        if (!Directory.Exists(folder)) return [];
        var result = new List<ServerBackupEntry>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.zip"))
        {
            try
            {
                var info = new FileInfo(file);
                result.Add(new ServerBackupEntry(info.FullName, info.Name, info.LastWriteTime, info.Length));
            }
            catch (Exception)
            {
                // 单个文件被占用或已删除：跳过即可，不影响其余备份
            }
        }
        return result.OrderByDescending(entry => entry.CreatedAt).ToList();
    }

    /// <summary>
    /// 把目录打包成备份 zip，返回生成的 zip 路径。
    /// <paramref name="label"/> 为空时用 <c>world</c>；同名时自动追加序号，不覆盖旧备份。
    /// </summary>
    public static async Task<string> CreateAsync(string sourceDirectory, string serverPath,
        string? label = null, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(sourceDirectory))
            throw new DirectoryNotFoundException($"要备份的目录不存在：{sourceDirectory}");

        var folder = GetFolder(serverPath);
        Directory.CreateDirectory(folder);
        var prefix = string.IsNullOrWhiteSpace(label) ? "world" : label!.Trim();
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var target = Path.Combine(folder, $"{prefix}-{stamp}.zip");
        for (var index = 2; File.Exists(target); index++)
            target = Path.Combine(folder, $"{prefix}-{stamp}-{index}.zip");

        await Task.Run(() => ZipFile.CreateFromDirectory(sourceDirectory, target, CompressionLevel.Fastest, false),
            cancellationToken).ConfigureAwait(false);
        return target;
    }

    /// <summary>
    /// 用备份覆盖世界目录：先备份现有世界，再删除并解压。
    /// 返回还原前的安全备份路径；世界目录原本不存在时为 null。
    /// </summary>
    public static async Task<string?> RestoreAsync(string serverPath, string worldDirectory, string zipPath,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(zipPath))
            throw new FileNotFoundException("备份文件不存在。", zipPath);
        if (string.IsNullOrWhiteSpace(worldDirectory))
            throw new ArgumentException("世界目录不能为空。", nameof(worldDirectory));

        string? safety = null;
        if (Directory.Exists(worldDirectory))
            safety = await CreateAsync(worldDirectory, serverPath, BeforeRestoreLabel, cancellationToken)
                .ConfigureAwait(false);

        await Task.Run(() =>
        {
            if (Directory.Exists(worldDirectory))
                Directory.Delete(worldDirectory, recursive: true);
            Directory.CreateDirectory(worldDirectory);
            ZipFile.ExtractToDirectory(zipPath, worldDirectory);
        }, cancellationToken).ConfigureAwait(false);
        return safety;
    }

    /// <summary>删除一份备份；文件不存在时静默返回。</summary>
    public static void Delete(string zipPath)
    {
        if (File.Exists(zipPath)) File.Delete(zipPath);
    }
}