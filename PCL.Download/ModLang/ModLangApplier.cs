using System.IO.Compression;
using System.Text;

namespace PCL.Download;

/// <summary>
/// 把语言文件补丁写回 jar。写入前备份、写入时用临时副本、校验后再原子替换；失败自动回滚。
/// </summary>
public sealed class ModLangApplier
{
    /// <summary>备份根目录（通常为 &lt;实例&gt;\PCL\ModLangBackup\&lt;时间戳&gt;）。</summary>
    public string BackupRoot { get; }

    public ModLangApplier(string backupRoot)
    {
        if (string.IsNullOrWhiteSpace(backupRoot)) throw new ArgumentException("备份目录不能为空", nameof(backupRoot));
        BackupRoot = Path.GetFullPath(backupRoot);
    }

    /// <summary>
    /// 把补丁写回指定 jar。
    /// </summary>
    /// <param name="jarPath">目标 jar。</param>
    /// <param name="patches">要写入的语言文件补丁；同一目标路径重复时以最后一条为准。</param>
    /// <param name="backupRelativePath">备份内的相对路径，例如 mods\foo.jar；为空时只保留文件名。</param>
    public ModLangApplyResult Apply(string jarPath, IReadOnlyList<ModLangPatch> patches, string? backupRelativePath = null)
    {
        if (patches.Count == 0)
        {
            return new ModLangApplyResult { Ok = true, WrittenFiles = 0 };
        }

        if (!File.Exists(jarPath))
        {
            return new ModLangApplyResult { Ok = false, Error = "jar 不存在" };
        }

        string fullPath = Path.GetFullPath(jarPath);
        var distinct = patches
            .GroupBy(p => ModLangDocument.NormalizeEntryPath(p.TargetEntryPath), StringComparer.OrdinalIgnoreCase)
            .Select(g => g.Last())
            .ToList();

        string tempPath = fullPath + "." + Guid.NewGuid().ToString("N") + ".modlang.tmp";
        string? backupPath = null;
        bool replaced = false;

        try
        {
            Directory.CreateDirectory(BackupRoot);
            WriteReadmeOnce();

            backupPath = BuildBackupPath(backupRelativePath ?? Path.GetFileName(fullPath));
            File.Copy(fullPath, backupPath, false);

            // 先改临时副本，原 jar 在替换成功前保持原样
            File.Copy(fullPath, tempPath, true);
            int originalCount;
            int removedCount = 0;

            using (var zip = ZipFile.Open(tempPath, ZipArchiveMode.Update))
            {
                originalCount = zip.Entries.Count;
                foreach (var patch in distinct)
                {
                    string target = ModLangDocument.NormalizeEntryPath(patch.TargetEntryPath);
                    var victims = zip.Entries
                        .Where(e => string.Equals(ModLangDocument.NormalizeEntryPath(e.FullName), target,
                            StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    removedCount += victims.Count;
                    foreach (var victim in victims) victim.Delete();

                    var entry = zip.CreateEntry(target, CompressionLevel.Optimal);
                    entry.LastWriteTime = DateTimeOffset.Now;
                    string content = patch.Kind == ModLangKind.Json
                        ? ModLangDocument.WriteJson(patch.Entries)
                        : ModLangDocument.WriteLegacy(patch.Entries);
                    byte[] bytes = new UTF8Encoding(false).GetBytes(content);
                    using var stream = entry.Open();
                    stream.Write(bytes, 0, bytes.Length);
                }
            }

            // 校验：条目数量对得上、每个目标都能读且非空
            using (var zip = ZipFile.OpenRead(tempPath))
            {
                int expected = originalCount - removedCount + distinct.Count;
                if (zip.Entries.Count != expected)
                {
                    throw new InvalidDataException($"jar 条目数异常（期望 {expected}，实际 {zip.Entries.Count}）");
                }

                foreach (var patch in distinct)
                {
                    string target = ModLangDocument.NormalizeEntryPath(patch.TargetEntryPath);
                    var entry = zip.Entries.FirstOrDefault(e =>
                        string.Equals(ModLangDocument.NormalizeEntryPath(e.FullName), target,
                            StringComparison.OrdinalIgnoreCase));
                    if (entry is null || entry.Length == 0)
                    {
                        throw new InvalidDataException($"目标文件写入后不可读：{target}");
                    }
                }
            }

            // 同目录内替换，优先走原子替换；跨卷/文件系统不支持时退化为覆盖复制
            try
            {
                File.Replace(tempPath, fullPath, null, true);
            }
            catch (Exception)
            {
                File.Copy(tempPath, fullPath, true);
            }

            replaced = true;
            return new ModLangApplyResult
            {
                Ok = true,
                BackupPath = backupPath,
                WrittenFiles = distinct.Count,
            };
        }
        catch (Exception ex)
        {
            bool rolledBack = false;
            if (!replaced && backupPath is not null && File.Exists(backupPath))
            {
                try
                {
                    File.Copy(backupPath, fullPath, true);
                    rolledBack = true;
                }
                catch
                {
                    // 回滚失败时把原因留在错误信息里，备份文件仍在
                }
            }

            string message = ex.Message;
            if (!rolledBack && backupPath is not null)
            {
                message += $"（原 jar 备份：{backupPath}）";
            }

            return new ModLangApplyResult
            {
                Ok = false,
                Error = message,
                BackupPath = backupPath,
                RolledBack = rolledBack,
            };
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
                // 临时文件清理失败不影响结果
            }
        }
    }

    private string BuildBackupPath(string relativePath)
    {
        string relative = relativePath.Replace('/', '\\').TrimStart('\\');
        // 防止调用方传入 .. 之类的路径
        relative = string.Join("\\", relative.Split('\\', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => s != "." && s != ".."));

        if (string.IsNullOrWhiteSpace(relative)) relative = "jar";
        string path = Path.Combine(BackupRoot, relative);
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        if (!File.Exists(path)) return path;

        string baseName = Path.Combine(directory ?? BackupRoot, Path.GetFileNameWithoutExtension(path));
        string extension = Path.GetExtension(path);
        for (int i = 2; i < 1000; i++)
        {
            string candidate = $"{baseName} ({i}){extension}";
            if (!File.Exists(candidate)) return candidate;
        }

        return path + "." + Guid.NewGuid().ToString("N");
    }

    private void WriteReadmeOnce()
    {
        string readme = Path.Combine(BackupRoot, "README.txt");
        if (File.Exists(readme)) return;
        File.WriteAllText(readme,
            "PCL Next · Mod 汉化备份\r\n" +
            "========================\r\n" +
            "本目录保存了写回语言文件前的原始 jar。\r\n" +
            "还原方法：把本目录下的 mods\\xxx.jar 复制回实例的 mods 目录，覆盖同名文件即可。\r\n" +
            "彩蛋改写的 MC 本体 jar 位于 versions\\<版本名>\\ 下，同样按相对路径覆盖回去。\r\n" +
            "本目录不会自动清理，可自行删除。\r\n",
            new UTF8Encoding(true));
    }
}
