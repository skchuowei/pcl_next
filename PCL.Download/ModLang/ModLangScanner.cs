using System.IO.Compression;
using System.Text.RegularExpressions;

namespace PCL.Download;

/// <summary>
/// 扫描 Mod jar 内的语言文件。纯 BCL，不依赖 WPF。
/// </summary>
public static class ModLangScanner
{
    private static readonly Regex SourceRegex = new(
        @"^(?:.*/)?lang/en_us\.(?<ext>json|lang)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ZhCnRegex = new(
        @"^(?:.*/)?lang/zh_cn\.(?:json|lang)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex LzhRegex = new(
        @"^(?:.*/)?lang/lzh\.json$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// 扫描单个 jar；没有任何语言文件时返回 null。
    /// </summary>
    public static ModLangMod? ScanJar(string jarPath)
    {
        if (string.IsNullOrWhiteSpace(jarPath) || !File.Exists(jarPath)) return null;

        string fullPath = Path.GetFullPath(jarPath);
        var info = new FileInfo(fullPath);
        using var zip = ZipFile.OpenRead(fullPath);

        // 同一路径可能有重复条目，取解压后体积最大的一条
        var entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.EndsWith('/')) continue;
            string normalized = ModLangDocument.NormalizeEntryPath(entry.FullName);
            if (!entries.TryGetValue(normalized, out var existing) || entry.Length > existing.Length)
            {
                entries[normalized] = entry;
            }
        }

        var sources = new List<ModLangSource>();
        var lzhPaths = new List<string>();
        bool hasZhCn = false;
        int lzhKeyCount = 0;

        foreach (var pair in entries)
        {
            string path = pair.Key;
            var entry = pair.Value;

            if (ZhCnRegex.IsMatch(path)) hasZhCn = true;

            if (LzhRegex.IsMatch(path))
            {
                lzhPaths.Add(path);
                try
                {
                    lzhKeyCount += ModLangDocument.ReadEntry(entry, ModLangKind.Json).Count;
                }
                catch
                {
                    // 坏文件不阻断扫描，彩蛋阶段会报错
                }
            }

            var match = SourceRegex.Match(path);
            if (!match.Success) continue;

            var kind = match.Groups["ext"].Value.Equals("lang", StringComparison.OrdinalIgnoreCase)
                ? ModLangKind.LegacyLang
                : ModLangKind.Json;
            string target = ModLangDocument.BuildTargetPath(path, kind);
            int keyCount = -1;
            string? error = null;
            try
            {
                keyCount = ModLangDocument.ReadEntry(entry, kind).Count;
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            sources.Add(new ModLangSource
            {
                EntryPath = path,
                TargetEntryPath = target,
                Kind = kind,
                TargetExists = entries.ContainsKey(target),
                KeyCount = keyCount,
                Error = error,
            });
        }

        if (sources.Count == 0 && lzhPaths.Count == 0) return null;

        sources.Sort((a, b) => string.Compare(a.EntryPath, b.EntryPath, StringComparison.OrdinalIgnoreCase));
        lzhPaths.Sort(StringComparer.OrdinalIgnoreCase);

        return new ModLangMod
        {
            FullPath = fullPath,
            FileName = info.Name,
            Size = info.Length,
            Sources = sources,
            HasZhCn = hasZhCn,
            LzhEntryPaths = lzhPaths,
            LzhKeyCount = lzhKeyCount,
        };
    }

    /// <summary>
    /// 扫描 mods 文件夹。默认只处理启用状态的 .jar。
    /// </summary>
    public static List<ModLangMod> ScanFolder(string modsFolder, bool includeDisabled = false)
    {
        var result = new List<ModLangMod>();
        if (string.IsNullOrWhiteSpace(modsFolder) || !Directory.Exists(modsFolder)) return result;

        var files = new List<string>(Directory.EnumerateFiles(modsFolder, "*.jar"));
        if (includeDisabled)
        {
            files.AddRange(Directory.EnumerateFiles(modsFolder, "*.jar.disabled"));
        }

        foreach (string file in files)
        {
            try
            {
                var mod = ScanJar(file);
                if (mod is not null) result.Add(mod);
            }
            catch
            {
                // 单个坏 jar 不阻断整体扫描
            }
        }

        result.Sort((a, b) => string.Compare(a.FileName, b.FileName, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    /// <summary>
    /// 读取 jar 内指定条目的语言文件（重复条目取体积最大的一条）。
    /// </summary>
    public static Dictionary<string, string> ReadEntryFromJar(string jarPath, string entryPath, ModLangKind kind)
    {
        using var zip = ZipFile.OpenRead(jarPath);
        ZipArchiveEntry? best = null;
        string normalizedEntry = ModLangDocument.NormalizeEntryPath(entryPath);
        foreach (var entry in zip.Entries)
        {
            if (!string.Equals(ModLangDocument.NormalizeEntryPath(entry.FullName), normalizedEntry,
                    StringComparison.OrdinalIgnoreCase)) continue;
            if (best is null || entry.Length > best.Length) best = entry;
        }

        if (best is null)
        {
            throw new FileNotFoundException($"jar 内找不到语言文件：{entryPath}", entryPath);
        }

        return ModLangDocument.ReadEntry(best, kind);
    }

    /// <summary>
    /// 判断 jar 是否含有指定条目；用于定位 MC 本体语言文件。
    /// </summary>
    public static bool JarContainsEntry(string jarPath, string entryPath, out int length)
    {
        length = 0;
        try
        {
            using var zip = ZipFile.OpenRead(jarPath);
            string normalized = ModLangDocument.NormalizeEntryPath(entryPath);
            foreach (var entry in zip.Entries)
            {
                if (!string.Equals(ModLangDocument.NormalizeEntryPath(entry.FullName), normalized,
                        StringComparison.OrdinalIgnoreCase)) continue;
                length = (int)Math.Min(entry.Length, int.MaxValue);
                return true;
            }
        }
        catch
        {
            // 损坏/占用的 jar 视为不含
        }

        return false;
    }

    /// <summary>
    /// 从候选 jar 中挑出第一个含指定条目的 jar；没有则返回 null。
    /// </summary>
    public static string? FindJarWithEntry(IEnumerable<string> jarPaths, string entryPath)
    {
        foreach (string jar in jarPaths)
        {
            if (!File.Exists(jar)) continue;
            if (JarContainsEntry(jar, entryPath, out _)) return jar;
        }

        return null;
    }
}
