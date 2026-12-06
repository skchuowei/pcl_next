using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using MeloongCore;
using Microsoft.VisualBasic;
using PCL.Download;

#nullable enable

namespace PCL;

/// <summary>汉化任务的选项。</summary>
public sealed class ModLangOptions
{
    /// <summary>翻译通道。</summary>
    public ModLangProvider Provider { get; init; } = ModLangProvider.Auto;

    /// <summary>是否覆盖已有的 zh_cn（默认 false，保护人工汉化）。</summary>
    public bool OverwriteExisting { get; init; }

    /// <summary>是否处理 .jar.disabled。</summary>
    public bool IncludeDisabled { get; init; }
}

/// <summary>汉化/文言任务的汇总结果。</summary>
public sealed class ModLangRunResult
{
    public int TotalJars { get; set; }
    public int ModsWithSource { get; set; }
    public int ModsTranslated { get; set; }
    public int ModsSkipped { get; set; }
    public int ModsFailed { get; set; }
    public int ModsWithLzh { get; set; }
    public int FilesWritten { get; set; }
    public int StringsTranslated { get; set; }
    public int StringsSkipped { get; set; }
    public int LzhFilesWritten { get; set; }
    public int LzhStrings { get; set; }
    public string BackupRoot { get; set; } = "";
    public List<string> Failures { get; } = new();
    public string Summary { get; set; } = "";
}

/// <summary>
/// 实例级 Mod 汉化服务：扫描 → 机器翻译 → 写回 jar → 汇总。
/// 所有耗时操作都在后台线程执行，调用方负责进度与线程切换。
/// </summary>
public static class ModLangService
{
    static ModLangService()
    {
        // .NET 的 Strings.StrConv 做繁简映射时要走 GB2312（代码页 936）；
        // 不注册 CodePagesEncodingProvider 会抛“系统不支持简体中文区域”，繁转会静默失败。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    private static readonly Regex PlaceholderRegex = new(@"%(?:\d+\$)?[sdf]|%%", RegexOptions.Compiled);
    private static readonly Dictionary<string, string?> VanillaLzhCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object VanillaLzhLock = new();

    /// <summary>实例的 mods 文件夹（带结尾斜杠）。</summary>
    public static string GetModsFolder(ModMinecraft.McInstance instance) =>
        Path.Combine(instance.PathIndie, "mods");

    /// <summary>mods 文件夹内的 jar 总数（含未启用）。</summary>
    public static int CountModJars(ModMinecraft.McInstance instance)
    {
        try
        {
            string folder = GetModsFolder(instance);
            if (!Directory.Exists(folder)) return 0;
            return Directory.EnumerateFiles(folder, "*.jar").Count()
                   + Directory.EnumerateFiles(folder, "*.jar.disabled").Count();
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>扫描实例 mods 文件夹。</summary>
    public static List<ModLangMod> Scan(ModMinecraft.McInstance instance, bool includeDisabled = false) =>
        ModLangScanner.ScanFolder(GetModsFolder(instance), includeDisabled);

    /// <summary>
    /// 对扫描结果执行汉化。report(progress 0~1, text) 会在每个文件前后被调用。
    /// </summary>
    public static ModLangRunResult Translate(ModMinecraft.McInstance instance, IReadOnlyList<ModLangMod> mods,
        ModLangOptions options, Action<double, string>? report, CancellationToken cancellationToken)
    {
        var result = new ModLangRunResult
        {
            TotalJars = CountModJars(instance),
            ModsWithSource = mods.Count(m => m.HasSource),
            ModsWithLzh = mods.Count(m => m.HasLzh),
        };

        var work = mods
            .Where(m => m.Sources.Any(s => !s.TargetExists || options.OverwriteExisting))
            .ToList();

        result.ModsSkipped = result.ModsWithSource - work.Count;
        if (work.Count == 0)
        {
            result.Summary = BuildSummary(result, "没有需要汉化的 Mod。");
            return result;
        }

        string backupRoot = CreateBackupRoot(instance);
        result.BackupRoot = backupRoot;
        var applier = new ModLangApplier(backupRoot);
        var cache = new ModLangCache(Path.Combine(ModBase.PathTemp, "Cache", "ModLangCache.json"));
        var chain = new ModLangTranslatorChain(options.Provider);
        var vanilla = TryLoadVanillaMap(instance);
        Logger.Info($"Mod 汉化开始：{work.Count} 个 Mod，通道 {chain.ProviderName}，缓存 {cache.Count} 条");

        int totalFiles = work.Sum(m => m.Sources.Count(s => !s.TargetExists || options.OverwriteExisting));
        int doneFiles = 0;

        foreach (var mod in work)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var patches = new List<ModLangPatch>();
            int modTranslated = 0;
            int modSkipped = 0;
            bool modFailed = false;

            foreach (var source in mod.Sources)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (source.TargetExists && !options.OverwriteExisting) continue;

                string label = $"{mod.FileName} · {Path.GetFileName(source.EntryPath)}";
                try
                {
                    if (source.KeyCount < 0)
                    {
                        result.Failures.Add($"{label}：读取失败（{source.Error ?? "未知错误"}）");
                        continue;
                    }

                    report?.Invoke((double)doneFiles / Math.Max(1, totalFiles), $"正在读取 {label}（{source.KeyCount} 条）");
                    var english = ModLangScanner.ReadEntryFromJar(mod.FullPath, source.EntryPath, source.Kind);
                    if (english.Count == 0) continue;

                    var stats = new TranslateStats();
                    var translated = TranslateEntries(english, cache, vanilla, chain, cancellationToken,
                        stats,
                        (done, total) => report?.Invoke(
                            (doneFiles + (double)done / Math.Max(1, total)) / Math.Max(1, totalFiles),
                            $"正在汉化 {label}（{done}/{total} 批）"));
                    modTranslated += stats.Translated;
                    modSkipped += stats.Skipped;

                    patches.Add(new ModLangPatch
                    {
                        SourceEntryPath = source.EntryPath,
                        TargetEntryPath = source.TargetEntryPath,
                        Kind = source.Kind,
                        Entries = translated,
                    });
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    if (!modFailed)
                    {
                        modFailed = true;
                        result.ModsFailed++;
                    }
                    result.Failures.Add($"{label}：{ex.Message}");
                    Logger.Warn(ex, $"Mod 汉化读取/翻译失败：{mod.FileName}");
                }
                finally
                {
                    doneFiles++;
                }
            }

            if (patches.Count == 0) continue;

            var applied = applier.Apply(mod.FullPath, patches, "mods\\" + mod.FileName);
            if (applied.Ok)
            {
                result.ModsTranslated++;
                result.FilesWritten += applied.WrittenFiles;
                result.StringsTranslated += modTranslated;
                result.StringsSkipped += modSkipped;
                Logger.Info($"Mod 汉化写回成功：{mod.FileName}，{applied.WrittenFiles} 个语言文件，{modTranslated} 条译文");
            }
            else
            {
                if (!modFailed)
                {
                    modFailed = true;
                    result.ModsFailed++;
                }
                result.Failures.Add($"{mod.FileName}：写回失败（{applied.Error}）");
                Logger.Warn($"Mod 汉化写回失败：{mod.FileName}，{applied.Error}");
            }

            cache.Save();
        }

        cache.Save(true);
        result.Summary = BuildSummary(result, null);
        report?.Invoke(1d, "汉化完成");
        return result;
    }

    /// <summary>
    /// 文言彩蛋：Mod 的 lzh.json + MC 本体 lzh.json 逐条繁转简，写为 zh_cn.json。
    /// </summary>
    public static ModLangRunResult ApplyWenyan(ModMinecraft.McInstance instance, Action<double, string>? report,
        CancellationToken cancellationToken)
    {
        var result = new ModLangRunResult { TotalJars = CountModJars(instance) };
        EnsureSimplifiedSupported();
        var mods = Scan(instance);
        var lzhMods = mods.Where(m => m.HasLzh).ToList();
        result.ModsWithLzh = lzhMods.Count;

        report?.Invoke(0.02d, "正在寻找 MC 本体的文言语言文件……");
        string? vanillaJar = FindVanillaJarWithLzh(instance);

        if (lzhMods.Count == 0 && vanillaJar is null)
        {
            result.Summary = "没有找到任何文言（lzh）语言文件。\n" +
                             "需要 MC 1.17+ 的版本 jar 或带 lzh.json 的 Mod。";
            return result;
        }

        string backupRoot = CreateBackupRoot(instance);
        result.BackupRoot = backupRoot;
        var applier = new ModLangApplier(backupRoot);
        int totalUnits = lzhMods.Count + (vanillaJar is null ? 0 : 1);
        int done = 0;

        foreach (var mod in lzhMods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var patches = new List<ModLangPatch>();
            try
            {
                foreach (string lzh in mod.LzhEntryPaths)
                {
                    patches.Add(ModLangWenyan.BuildPatch(mod.FullPath, lzh, ToSimplified));
                }

                if (patches.Count == 0) continue;
                report?.Invoke((double)done / Math.Max(1, totalUnits),
                    $"正在把文言转成简体：{mod.FileName}（{patches.Count} 个文件）");
                var applied = applier.Apply(mod.FullPath, patches, "mods\\" + mod.FileName);
                if (applied.Ok)
                {
                    result.FilesWritten += applied.WrittenFiles;
                    result.LzhFilesWritten += applied.WrittenFiles;
                    result.LzhStrings += patches.Sum(p => p.Entries.Count);
                }
                else
                {
                    result.ModsFailed++;
                    result.Failures.Add($"{mod.FileName}：{applied.Error}");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.ModsFailed++;
                result.Failures.Add($"{mod.FileName}：{ex.Message}");
                Logger.Warn(ex, $"文言转换失败：{mod.FileName}");
            }
            finally
            {
                done++;
            }
        }

        if (vanillaJar is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                report?.Invoke(0.95d, "正在把 MC 本体的文言转成简体（会备份原 jar）……");
                var patch = ModLangWenyan.BuildPatch(vanillaJar, "assets/minecraft/lang/lzh.json", ToSimplified);
                string relative = string.IsNullOrWhiteSpace(ModMinecraft.McFolderSelected)
                    ? Path.Combine("versions", instance.Name, Path.GetFileName(vanillaJar))
                    : Path.GetRelativePath(ModMinecraft.McFolderSelected, vanillaJar);
                if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar))
                    relative = Path.Combine("versions", instance.Name, Path.GetFileName(vanillaJar));
                var applied = applier.Apply(vanillaJar, [patch], relative);
                if (applied.Ok)
                {
                    result.FilesWritten += applied.WrittenFiles;
                    result.LzhFilesWritten += applied.WrittenFiles;
                    result.LzhStrings += patch.Entries.Count;
                }
                else
                {
                    result.Failures.Add($"MC 本体写回失败：{applied.Error}");
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Failures.Add($"MC 本体：{ex.Message}");
                Logger.Warn(ex, "MC 本体文言转换失败");
            }
        }

        result.Summary = BuildWenyanSummary(result, vanillaJar);
        report?.Invoke(1d, "文言彩蛋完成");
        return result;
    }

    /// <summary>定位带 lzh.json 的 MC 本体 jar；找不到返回 null。</summary>
    public static string? FindVanillaJarWithLzh(ModMinecraft.McInstance instance)
    {
        string key = ModMinecraft.McFolderSelected + "|" + instance.Name;
        lock (VanillaLzhLock)
        {
            if (VanillaLzhCache.TryGetValue(key, out string? cached)) return cached;
        }

        string? found = null;
        foreach (string jar in EnumerateVanillaCandidates(instance, true))
        {
            if (ModLangScanner.JarContainsEntry(jar, "assets/minecraft/lang/lzh.json", out _))
            {
                found = jar;
                break;
            }
        }

        lock (VanillaLzhLock)
        {
            VanillaLzhCache[key] = found;
        }

        if (found is not null) Logger.Info($"找到 MC 本体文言文件：{found}");
        return found;
    }

    /// <summary>备份根目录（用于 UI 展示/打开）；未执行任务时返回时间戳目录，不保证存在。</summary>
    public static string GetBackupRoot(ModMinecraft.McInstance instance) =>
        Path.Combine(instance.PathIndie, "PCL", "ModLangBackup");

    private static string CreateBackupRoot(ModMinecraft.McInstance instance)
    {
        string root = Path.Combine(GetBackupRoot(instance), DateTime.Now.ToString("yyyyMMdd-HHmmss"));
        string candidate = root;
        for (int i = 2; Directory.Exists(candidate) && i < 1000; i++)
        {
            candidate = root + "-" + i;
        }

        Directory.CreateDirectory(candidate);
        return candidate;
    }

    private static Dictionary<string, string> TranslateEntries(
        Dictionary<string, string> source,
        ModLangCache cache,
        IReadOnlyDictionary<string, string>? vanilla,
        ModLangTranslatorChain chain,
        CancellationToken cancellationToken,
        TranslateStats stats,
        Action<int, int>? batchReport)
    {
        var result = new Dictionary<string, string>(source.Count, StringComparer.Ordinal);
        var pending = new List<PendingValue>();
        var valueToKeys = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var pair in source)
        {
            string value = pair.Value;
            if (!ModLangDocument.ShouldTranslate(value))
            {
                result[pair.Key] = value;
                continue;
            }

            if (cache.TryGet(value, out string cached))
            {
                result[pair.Key] = cached;
                stats.Translated++;
                continue;
            }

            if (ModLangGlossary.TryGet(value.Trim(), out string glossary))
            {
                result[pair.Key] = glossary;
                stats.Translated++;
                continue;
            }

            if (vanilla is not null && vanilla.TryGetValue(value, out string? official))
            {
                result[pair.Key] = official;
                stats.Translated++;
                continue;
            }

            if (value.Length > 3000)
            {
                result[pair.Key] = value;
                stats.Skipped++;
                continue;
            }

            if (!valueToKeys.TryGetValue(value, out var keys))
            {
                keys = new List<string>();
                valueToKeys[value] = keys;
            }

            keys.Add(pair.Key);
        }

        foreach (var pair in valueToKeys)
        {
            var shielded = Shield(pair.Key);
            pending.Add(new PendingValue(pair.Key, shielded.Item1, shielded.Item2, pair.Value));
        }

        int batchCount = 0;
        int totalBatches = Math.Max(1, CountBatches(pending, chain.MaxBatchChars));
        var batch = new List<PendingValue>();
        int chars = 0;

        void Flush()
        {
            if (batch.Count == 0) return;
            cancellationToken.ThrowIfCancellationRequested();
            var items = batch.ToList();
            try
            {
                var outputs = chain.Translate(items.Select(i => i.Shielded).ToList(), cancellationToken);
                if (outputs.Length != items.Count) throw new FormatException("译文数量与请求不一致");
                ApplyBatch(items, outputs, result, cache, stats);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // 整批失败时逐条重试，避免一条坏数据拖垮整批
                foreach (var item in items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var one = chain.Translate([item.Shielded], cancellationToken);
                        ApplyBatch([item], one, result, cache, stats);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch
                    {
                        foreach (string key in item.Keys)
                        {
                            result[key] = item.Source;
                            stats.Skipped++;
                        }
                    }
                }
            }

            batch.Clear();
            chars = 0;
            batchCount++;
            batchReport?.Invoke(batchCount, totalBatches);
        }

        foreach (var item in pending)
        {
            if (batch.Count >= 40 || (batch.Count > 0 && chars + item.Shielded.Length + 3 > chain.MaxBatchChars))
            {
                Flush();
            }

            batch.Add(item);
            chars += item.Shielded.Length + 3;
        }

        Flush();
        return result;
    }

    private static void ApplyBatch(List<PendingValue> items, string[] outputs, Dictionary<string, string> result,
        ModLangCache cache, TranslateStats stats)
    {
        if (outputs.Length != items.Count) throw new FormatException("译文数量与请求不一致");
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            string restored = Restore(outputs[i], item.Tokens);
            if (string.IsNullOrWhiteSpace(restored) || !ModLangDocument.PlaceholdersMatch(item.Source, restored))
            {
                foreach (string key in item.Keys)
                {
                    result[key] = item.Source;
                    stats.Skipped++;
                }

                continue;
            }

            foreach (string key in item.Keys)
            {
                result[key] = restored;
                stats.Translated++;
            }

            cache.Put(item.Source, restored);
        }
    }

    private static int CountBatches(List<PendingValue> pending, int maxChars)
    {
        int batches = 0;
        int chars = 0;
        int count = 0;
        foreach (var item in pending)
        {
            if (count >= 40 || (count > 0 && chars + item.Shielded.Length + 3 > maxChars))
            {
                batches++;
                chars = 0;
                count = 0;
            }

            chars += item.Shielded.Length + 3;
            count++;
        }

        return batches + (count > 0 ? 1 : 0);
    }

    private static (string Text, List<string> Tokens) Shield(string value)
    {
        var matches = PlaceholderRegex.Matches(value);
        if (matches.Count == 0) return (value, new List<string>());
        if (matches.Count > 0x1900) return (value, new List<string>()); // PUA 不够用，放弃屏蔽，交给占位符校验兜底

        var tokens = new List<string>(matches.Count);
        var builder = new StringBuilder(value.Length + 8);
        int last = 0;
        for (int i = 0; i < matches.Count; i++)
        {
            builder.Append(value, last, matches[i].Index - last);
            builder.Append((char)(0xE000 + i));
            tokens.Add(matches[i].Value);
            last = matches[i].Index + matches[i].Length;
        }

        builder.Append(value, last, value.Length - last);
        return (builder.ToString(), tokens);
    }

    private static string Restore(string translated, List<string> tokens)
    {
        if (tokens.Count == 0) return translated;
        var builder = new StringBuilder(translated);
        for (int i = 0; i < tokens.Count; i++)
        {
            builder.Replace(((char)(0xE000 + i)).ToString(), tokens[i]);
        }

        return builder.ToString();
    }

    private static Dictionary<string, string>? TryLoadVanillaMap(ModMinecraft.McInstance instance)
    {
        try
        {
            foreach (string jar in EnumerateVanillaCandidates(instance, false))
            {
                if (!ModLangScanner.JarContainsEntry(jar, "assets/minecraft/lang/en_us.json", out _) ||
                    !ModLangScanner.JarContainsEntry(jar, "assets/minecraft/lang/zh_cn.json", out _))
                {
                    continue;
                }

                var english = ModLangScanner.ReadEntryFromJar(jar, "assets/minecraft/lang/en_us.json", ModLangKind.Json);
                var chinese = ModLangScanner.ReadEntryFromJar(jar, "assets/minecraft/lang/zh_cn.json", ModLangKind.Json);
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var pair in english)
                {
                    if (!chinese.TryGetValue(pair.Key, out string? official)) continue;
                    if (string.IsNullOrWhiteSpace(official) || official == pair.Value) continue;
                    if (!ModLangDocument.ShouldTranslate(pair.Value)) continue;
                    map.TryAdd(pair.Value, official);
                }

                if (map.Count > 0)
                {
                    Logger.Info($"载入原版词表 {map.Count} 条，用于统一 Mod 术语");
                    return map;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "载入原版词表失败，将只用翻译记忆与内置术语表");
        }

        return null;
    }

    private static IEnumerable<string> EnumerateVanillaCandidates(ModMinecraft.McInstance instance, bool includeAllVersions)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string instanceJar = Path.Combine(instance.PathVersion, instance.Name + ".jar");
        if (File.Exists(instanceJar) && seen.Add(Path.GetFullPath(instanceJar)))
        {
            yield return instanceJar;
        }

        string root = ModMinecraft.McFolderSelected;
        if (!string.IsNullOrWhiteSpace(root))
        {
            string clientRoot = Path.Combine(root, "libraries", "net", "minecraft", "client");
            if (Directory.Exists(clientRoot))
            {
                foreach (string jar in Directory.EnumerateFiles(clientRoot, "*.jar", SearchOption.AllDirectories))
                {
                    if (seen.Add(Path.GetFullPath(jar))) yield return jar;
                }
            }

            if (includeAllVersions)
            {
                string versionsRoot = Path.Combine(root, "versions");
                if (Directory.Exists(versionsRoot))
                {
                    // 只扫每个版本文件夹顶层的版本 jar，不能递归进 mods/，
                    // 否则带 lzh 的 Mod 会被误认成 “MC 本体” 再写回一次。
                    foreach (string versionDir in Directory.EnumerateDirectories(versionsRoot))
                    {
                        foreach (string jar in Directory.EnumerateFiles(versionDir, "*.jar", SearchOption.TopDirectoryOnly))
                        {
                            if (seen.Add(Path.GetFullPath(jar))) yield return jar;
                        }
                    }
                }
            }
        }
    }

    /// <summary>繁体汉字 → 简体汉字。Windows 侧由 Microsoft.VisualBasic 提供映射表。</summary>
    private static string ToSimplified(string text) => Strings.StrConv(text, VbStrConv.SimplifiedChinese) ?? text;

    /// <summary>启动时自检繁简映射，避免系统缺少代码页时把繁体原样写成 zh_cn。</summary>
    private static void EnsureSimplifiedSupported()
    {
        if (ToSimplified("繁體") == "繁體")
            throw new InvalidOperationException("系统缺少简体中文代码页（936），无法把文言文转成简体。请安装简体中文语言支持后重试。");
    }

    private sealed class TranslateStats
    {
        public int Translated;
        public int Skipped;
    }

    private static string BuildSummary(ModLangRunResult result, string? prefix)
    {
        var builder = new StringBuilder();
        if (!string.IsNullOrEmpty(prefix)) builder.AppendLine(prefix);
        builder.AppendLine($"扫描到 {result.ModsWithSource} 个带英文语言文件的 Mod（共 {result.TotalJars} 个 jar）。");
        builder.AppendLine($"本次汉化 {result.ModsTranslated} 个 Mod，写入 {result.FilesWritten} 个语言文件；" +
                           $"跳过 {result.ModsSkipped} 个已含中文的 Mod，失败 {result.ModsFailed} 个。");
        builder.AppendLine($"共翻译 {result.StringsTranslated} 条；保留英文 {result.StringsSkipped} 条（占位符不一致/超长）。");
        if (!string.IsNullOrEmpty(result.BackupRoot)) builder.AppendLine($"原文件备份：{result.BackupRoot}");
        if (result.Failures.Count > 0)
        {
            builder.AppendLine("失败/提示：");
            foreach (string failure in result.Failures.Take(8)) builder.AppendLine("· " + failure);
            if (result.Failures.Count > 8) builder.AppendLine($"· …共 {result.Failures.Count} 条，详见 Log1.txt");
        }

        return builder.ToString().TrimEnd();
    }

    private static string BuildWenyanSummary(ModLangRunResult result, string? vanillaJar)
    {
        var builder = new StringBuilder();
        builder.AppendLine("文言文彩蛋（lzh → 简体）：");
        builder.AppendLine($"处理 {result.LzhFilesWritten} 个语言文件，转换 {result.LzhStrings} 条文本；失败 {result.ModsFailed} 个。");
        builder.AppendLine(vanillaJar is null
            ? "MC 本体：未找到 lzh.json（该版本低于 1.17，或语言文件不在本地）。"
            : $"MC 本体：{Path.GetFileName(vanillaJar)}");
        if (!string.IsNullOrEmpty(result.BackupRoot)) builder.AppendLine($"原文件备份：{result.BackupRoot}");
        if (result.Failures.Count > 0)
        {
            builder.AppendLine("提示：");
            foreach (string failure in result.Failures.Take(6)) builder.AppendLine("· " + failure);
        }

        builder.AppendLine("注意：这会把中文界面换成简体文言文；用备份可随时还原。");
        return builder.ToString().TrimEnd();
    }

    private sealed record PendingValue(string Source, string Shielded, List<string> Tokens, List<string> Keys);
}
