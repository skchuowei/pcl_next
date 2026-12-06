using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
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
    private static int _busy;

    /// <summary>是否有 Mod 汉化后台任务正在运行；用于禁用全局启动按钮。</summary>
    public static bool IsBusy => Volatile.Read(ref _busy) != 0;

    /// <summary>后台任务忙碌状态变化。可能在任意线程触发，订阅方需自行切回 UI 线程。</summary>
    public static event Action? BusyChanged;

    public static void SetBusy(bool busy)
    {
        int next = busy ? 1 : 0;
        if (Interlocked.Exchange(ref _busy, next) == next) return;
        BusyChanged?.Invoke();
    }

    /// <summary>MC 本体文言来源：旧版在 jar 内，1.17+ 通常在 assets 对象的语言文件里。</summary>
    private sealed class VanillaLzhSource
    {
        public string Kind { get; init; } = "jar";
        public string? JarPath { get; init; }
        public string? IndexId { get; init; }
        public string? LzhPath { get; init; }
        public string? ZhCnPath { get; init; }
    }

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
    /// 第一阶段：只读取并整理所有待译词条，不翻译、不写 jar。
    /// 这样可以在真正发起翻译前拿到完整词表，并按全局去重后再统一翻译。
    /// </summary>
    public static ModLangSession CollectSession(ModMinecraft.McInstance instance, IReadOnlyList<ModLangMod> mods,
        ModLangOptions options, Action<double, string>? report, CancellationToken cancellationToken)
    {
        var session = new ModLangSession { Instance = instance, Options = options };
        var work = mods
            .Where(m => m.Sources.Any(s => !s.TargetExists || options.OverwriteExisting))
            .ToList();
        if (work.Count == 0)
        {
            report?.Invoke(1d, "没有需要整理的 Mod。");
            return session;
        }

        int doneMods = 0;
        foreach (var mod in work)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool any = false;
            foreach (var source in mod.Sources)
            {
                if (source.TargetExists && !options.OverwriteExisting) continue;
                string label = $"{mod.FileName} · {Path.GetFileName(source.EntryPath)}";
                try
                {
                    if (source.KeyCount < 0)
                    {
                        session.Failures.Add($"{label}：读取失败（{source.Error ?? "未知错误"}）");
                        continue;
                    }

                    var english = ModLangScanner.ReadEntryFromJar(mod.FullPath, source.EntryPath, source.Kind);
                    if (english.Count == 0) continue;
                    any = true;
                    foreach (var pair in english)
                    {
                        session.Entries.Add(new ModLangEntry
                        {
                            Mod = mod,
                            Source = source,
                            Key = pair.Key,
                            English = pair.Value,
                            Chinese = pair.Value,
                            Translatable = ModLangDocument.ShouldTranslate(pair.Value),
                        });
                    }
                }
                catch (Exception ex)
                {
                    session.Failures.Add($"{label}：{ex.Message}");
                    Logger.Warn(ex, $"Mod 汉化读取词条失败：{mod.FileName}");
                }
            }

            if (any) session.Mods.Add(mod);
            doneMods++;
            report?.Invoke(0.12 * doneMods / Math.Max(1, work.Count),
                $"整理词条：{mod.FileName}（已收集 {session.Entries.Count} 条）");
        }

        report?.Invoke(0.12, $"整理完成：{session.Mods.Count} 个 Mod，{session.Entries.Count} 条词条，其中 {session.TranslatableCount} 条待翻译。");
        Logger.Info($"Mod 汉化词条整理完成：{session.Mods.Count} 个 Mod，{session.Entries.Count} 条词条");
        return session;
    }

    /// <summary>
    /// 第二阶段：把所有 Mod 的英文词条全局去重后统一翻译，结果只写入会话，不碰 jar。
    /// 多线程按分片并行请求；每个分片独立持有翻译链，避免共享 token 状态。
    /// </summary>
    public static void TranslateSession(ModLangSession session, Action<double, string>? report,
        CancellationToken cancellationToken)
    {
        var values = session.Entries
            .Where(e => e.Translatable)
            .Select(e => e.English)
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (values.Count == 0)
        {
            report?.Invoke(1d, "没有需要翻译的英文词条。");
            return;
        }

        report?.Invoke(0.12, $"正在统一翻译 {values.Count} 条英文词条……");
        var cache = new ModLangCache(Path.Combine(ModBase.PathTemp, "Cache", "ModLangCache.json"));
        var vanilla = TryLoadVanillaMap(session.Instance);
        int shardCount = Math.Clamp(Math.Max(2, Environment.ProcessorCount / 2), 2, 4);
        if (values.Count < 32) shardCount = 1;

        var shards = new List<Dictionary<string, string>>(shardCount);
        for (int i = 0; i < shardCount; i++) shards.Add(new Dictionary<string, string>(StringComparer.Ordinal));
        for (int i = 0; i < values.Count; i++) shards[i % shardCount][values[i]] = values[i];

        var translated = new Dictionary<string, string>(values.Count, StringComparer.Ordinal);
        var estimateChain = new ModLangTranslatorChain(session.Options.Provider);
        int estimatedBatches = Math.Max(1,
            (values.Count + estimateChain.MaxBatchItems - 1) / Math.Max(1, estimateChain.MaxBatchItems));
        int knownBatches = 0;
        int doneBatches = 0;
        int lastPercent = 12;
        object progressLock = new();
        Action<int, int> batchReport = (done, total) =>
        {
            lock (progressLock)
            {
                if (done == 1) knownBatches += total;
                doneBatches++;
                int denominator = Math.Max(estimatedBatches, Math.Max(knownBatches, doneBatches));
                int percent = Math.Min(94, 12 + (int)(82.0 * doneBatches / Math.Max(1, denominator)));
                if (percent > lastPercent) lastPercent = percent;
                report?.Invoke(lastPercent / 100d,
                    $"统一翻译中：{doneBatches}/{denominator} 批（{shardCount} 组并行）……");
            }
        };
        var options = new ParallelOptions
        {
            MaxDegreeOfParallelism = shardCount,
            CancellationToken = cancellationToken,
        };

        Parallel.ForEach(shards, options, shard =>
        {
            if (shard.Count == 0) return;
            var stats = new TranslateStats();
            var chain = new ModLangTranslatorChain(session.Options.Provider);
            var local = TranslateEntries(shard, cache, vanilla, chain, cancellationToken, stats, batchReport);
            lock (translated)
            {
                foreach (var pair in local) translated[pair.Key] = pair.Value;
            }
        });

        report?.Invoke(0.94, $"统一翻译完成，正在合并 {values.Count} 条词条的译文……");

        cache.Save(true);
        int changed = 0;
        foreach (var entry in session.Entries)
        {
            if (translated.TryGetValue(entry.English, out string? value) && !string.IsNullOrWhiteSpace(value))
            {
                entry.Chinese = value;
                if (!string.Equals(value, entry.English, StringComparison.Ordinal)) changed++;
            }
        }

        report?.Invoke(1d, $"翻译完成：{changed} 条已翻译，{session.TranslatableCount - changed} 条保留英文。");
        Logger.Info($"Mod 汉化统一翻译完成：{values.Count} 条唯一英文，{changed} 条得到中文");
    }

    /// <summary>
    /// 第三阶段：按会话中当前的对照表（含用户手工修改）重新打包 jar。
    /// 只有这一步会创建备份并写回。
    /// </summary>
    public static ModLangRunResult ApplySession(ModLangSession session, Action<double, string>? report,
        CancellationToken cancellationToken)
    {
        var result = new ModLangRunResult
        {
            TotalJars = CountModJars(session.Instance),
            ModsWithSource = session.Mods.Count,
            ModsWithLzh = session.Mods.Count(m => m.HasLzh),
        };
        if (session.Mods.Count == 0)
        {
            result.Summary = BuildSummary(result, "没有可写回的 Mod。");
            return result;
        }

        string backupRoot = CreateBackupRoot(session.Instance);
        result.BackupRoot = backupRoot;
        var applier = new ModLangApplier(backupRoot);
        int doneMods = 0;

        foreach (var mod in session.Mods)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var modEntries = session.Entries.Where(e => string.Equals(e.Mod.FullPath, mod.FullPath, StringComparison.OrdinalIgnoreCase)).ToList();
            var patches = new List<ModLangPatch>();
            foreach (var group in modEntries.GroupBy(e => e.Source.EntryPath, StringComparer.Ordinal))
            {
                var first = group.First();
                var entries = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var entry in group)
                {
                    string value = string.IsNullOrWhiteSpace(entry.Chinese) ? entry.English : entry.Chinese;
                    entries[entry.Key] = value;
                }

                patches.Add(new ModLangPatch
                {
                    SourceEntryPath = first.Source.EntryPath,
                    TargetEntryPath = first.Source.TargetEntryPath,
                    Kind = first.Source.Kind,
                    Entries = entries,
                });
            }

            int modTranslated = modEntries.Count(e => e.Translatable && !string.Equals(e.Chinese, e.English, StringComparison.Ordinal));
            int modSkipped = modEntries.Count(e => e.Translatable && string.Equals(e.Chinese, e.English, StringComparison.Ordinal));
            if (patches.Count == 0)
            {
                doneMods++;
                continue;
            }

            try
            {
                var applied = applier.Apply(mod.FullPath, patches, "mods\\" + mod.FileName);
                if (applied.Ok)
                {
                    result.ModsTranslated++;
                    result.FilesWritten += applied.WrittenFiles;
                    result.StringsTranslated += modTranslated;
                    result.StringsSkipped += modSkipped;
                    Logger.Info($"Mod 汉化重新打包成功：{mod.FileName}，{applied.WrittenFiles} 个语言文件，{modTranslated} 条译文");
                }
                else
                {
                    result.ModsFailed++;
                    result.Failures.Add($"{mod.FileName}：写回失败（{applied.Error}）");
                    Logger.Warn($"Mod 汉化重新打包失败：{mod.FileName}，{applied.Error}");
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
                Logger.Warn(ex, $"Mod 汉化重新打包失败：{mod.FileName}");
            }

            doneMods++;
            report?.Invoke((double)doneMods / Math.Max(1, session.Mods.Count), $"正在重新打包：{mod.FileName}");
        }

        result.Summary = BuildSummary(result, "已按当前对照表重新打包 jar。");
        report?.Invoke(1d, "重新打包完成");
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
        VanillaLzhSource? vanilla = FindVanillaSource(instance);

        if (lzhMods.Count == 0 && vanilla is null)
        {
            result.Summary = "没有找到任何文言（lzh）语言文件。\n" +
                             "需要 MC 1.17+ 的完整资源文件，或带 lzh.json 的 Mod。";
            return result;
        }

        string backupRoot = CreateBackupRoot(instance);
        result.BackupRoot = backupRoot;
        var applier = new ModLangApplier(backupRoot);
        int totalUnits = lzhMods.Count + (vanilla is null ? 0 : 1);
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

        if (vanilla is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (vanilla.Kind == "asset")
                {
                    report?.Invoke(0.95d, "正在把 MC 本体的文言转成简体（生成资源包）……");
                    var assetApply = ApplyVanillaAsset(instance, vanilla, backupRoot);
                    if (assetApply.Written)
                    {
                        result.FilesWritten++;
                        result.LzhFilesWritten++;
                        result.LzhStrings += assetApply.Strings;
                    }
                    if (assetApply.Error is not null)
                        result.Failures.Add("MC 本体资源包：" + assetApply.Error);
                }
                else
                {
                    string jar = vanilla.JarPath!;
                    report?.Invoke(0.95d, "正在把 MC 本体的文言转成简体（会备份原 jar）……");
                    var patch = ModLangWenyan.BuildPatch(jar, "assets/minecraft/lang/lzh.json", ToSimplified);
                    string relative = string.IsNullOrWhiteSpace(ModMinecraft.McFolderSelected)
                        ? Path.Combine("versions", instance.Name, Path.GetFileName(jar))
                        : Path.GetRelativePath(ModMinecraft.McFolderSelected, jar);
                    if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar))
                        relative = Path.Combine("versions", instance.Name, Path.GetFileName(jar));
                    var applied = applier.Apply(jar, [patch], relative);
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

        result.Summary = BuildWenyanSummary(result, vanilla);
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

    /// <summary>优先从 assets 索引找 MC 本体 lzh；老版本再回退到版本 jar。</summary>
    private static VanillaLzhSource? FindVanillaSource(ModMinecraft.McInstance instance)
    {
        VanillaLzhSource? asset = FindVanillaAssetSource(instance);
        if (asset is not null) return asset;

        string? jar = FindVanillaJarWithLzh(instance);
        return jar is null ? null : new VanillaLzhSource { Kind = "jar", JarPath = jar };
    }

    /// <summary>从 assets/indexes/*.json + assets/objects 找 lzh.json，兼容 1.17+ 的原版资源布局。</summary>
    private static VanillaLzhSource? FindVanillaAssetSource(ModMinecraft.McInstance instance)
    {
        string root = ModMinecraft.McFolderSelected;
        if (string.IsNullOrWhiteSpace(root)) return null;

        string assetsRoot = Path.Combine(root, "assets");
        string indexesRoot = Path.Combine(assetsRoot, "indexes");
        if (!Directory.Exists(indexesRoot)) return null;

        var ids = new List<string>();
        try
        {
            string versionJson = Path.Combine(instance.PathVersion, instance.Name + ".json");
            if (File.Exists(versionJson))
            {
                var versionNode = JsonNode.Parse(File.ReadAllText(versionJson, Encoding.UTF8));
                string? id = versionNode?["assetIndex"]?["id"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(id)) ids.Add(id);
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"读取实例资源索引 ID 失败：{ex.Message}");
        }

        foreach (string file in Directory.EnumerateFiles(indexesRoot, "*.json"))
        {
            string id = Path.GetFileNameWithoutExtension(file);
            if (!ids.Contains(id, StringComparer.OrdinalIgnoreCase)) ids.Add(id);
        }

        foreach (string id in ids)
        {
            try
            {
                string indexPath = Path.Combine(indexesRoot, id + ".json");
                if (!File.Exists(indexPath)) continue;

                var indexNode = JsonNode.Parse(File.ReadAllText(indexPath, Encoding.UTF8));
                string? lzhHash = indexNode?["objects"]?["minecraft/lang/lzh.json"]?["hash"]?.GetValue<string>();
                string? lzhPath = AssetObjectPath(assetsRoot, lzhHash);
                if (lzhPath is null || !File.Exists(lzhPath)) continue;

                string? zhHash = indexNode?["objects"]?["minecraft/lang/zh_cn.json"]?["hash"]?.GetValue<string>();
                string? zhPath = AssetObjectPath(assetsRoot, zhHash);
                if (zhPath is not null && !File.Exists(zhPath)) zhPath = null;

                Logger.Info($"找到 MC 本体文言资源：index={id}，对象 {lzhHash}");
                return new VanillaLzhSource
                {
                    Kind = "asset",
                    IndexId = id,
                    LzhPath = lzhPath,
                    ZhCnPath = zhPath,
                };
            }
            catch (Exception ex)
            {
                Logger.Warn($"解析资源索引 {id}.json 失败：{ex.Message}");
            }
        }

        return null;
    }

    private static string? AssetObjectPath(string assetsRoot, string? hash)
    {
        if (string.IsNullOrWhiteSpace(hash) || hash.Length != 40 || !hash.All(Uri.IsHexDigit)) return null;
        return Path.Combine(assetsRoot, "objects", hash[..2], hash);
    }

    private static Dictionary<string, string> ReadJsonFile(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return ModLangDocument.ReadJson(stream);
    }

    /// <summary>把原版 lzh 转成简体，生成一个覆盖 zh_cn 的资源包，并尝试写入 options.txt 启用。</summary>
    private static (bool Written, int Strings, string? Error) ApplyVanillaAsset(
        ModMinecraft.McInstance instance, VanillaLzhSource source, string backupRoot)
    {
        string temp = "";
        try
        {
            var lzh = ReadJsonFile(source.LzhPath!);
            if (lzh.Count == 0) return (false, 0, "lzh.json 为空");

            Dictionary<string, string> merged = source.ZhCnPath is not null && File.Exists(source.ZhCnPath)
                ? ReadJsonFile(source.ZhCnPath)
                : new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in lzh)
            {
                if (!string.IsNullOrWhiteSpace(pair.Value))
                    merged[pair.Key] = ToSimplified(pair.Value);
            }

            string packDir = Path.Combine(instance.PathIndie, "resourcepacks");
            Directory.CreateDirectory(packDir);
            const string packName = "PCL_ModLang_Vanilla.zip";
            string packPath = Path.Combine(packDir, packName);
            temp = packPath + ".tmp";
            if (File.Exists(temp)) File.Delete(temp);
            WriteResourcePack(temp, merged);

            if (File.Exists(packPath))
            {
                string backupDir = Path.Combine(backupRoot, "resourcepacks");
                Directory.CreateDirectory(backupDir);
                File.Copy(packPath, Path.Combine(backupDir, packName), true);
                File.Replace(temp, packPath, null);
            }
            else
            {
                File.Move(temp, packPath);
            }
            temp = "";

            string? enableError = TryEnableResourcePack(instance, packName, backupRoot);
            return (true, lzh.Count, enableError);
        }
        catch (Exception ex)
        {
            return (false, 0, ex.Message);
        }
        finally
        {
            if (!string.IsNullOrEmpty(temp))
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 清理临时文件失败不影响结果 */ }
            }
        }
    }

    private static void WriteResourcePack(string path, IReadOnlyDictionary<string, string> entries)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        var meta = zip.CreateEntry("pack.mcmeta", CompressionLevel.Optimal);
        using (var writer = new StreamWriter(meta.Open(), new UTF8Encoding(false)))
        {
            writer.Write("{\"pack\":{\"pack_format\":15,\"description\":\"PCL ModLang 文言转简体\"}}");
        }

        var lang = zip.CreateEntry("assets/minecraft/lang/zh_cn.json", CompressionLevel.Optimal);
        using (var writer = new StreamWriter(lang.Open(), new UTF8Encoding(false)))
        {
            writer.Write(ModLangDocument.WriteJson(entries));
        }
    }

    private static string? TryEnableResourcePack(ModMinecraft.McInstance instance, string packName, string backupRoot)
    {
        try
        {
            string optionsPath = Path.Combine(instance.PathIndie, "options.txt");
            string packId = "file/" + packName;
            var lines = File.Exists(optionsPath) ? File.ReadAllLines(optionsPath).ToList() : new List<string>();
            if (File.Exists(optionsPath))
            {
                Directory.CreateDirectory(backupRoot);
                File.Copy(optionsPath, Path.Combine(backupRoot, "options.txt"), true);
            }

            if (!TryUpsertPackLine(lines, "resourcePacks", packId, true))
                return "options.txt 的 resourcePacks 格式无法解析，请在游戏里手动启用 PCL_ModLang_Vanilla.zip";
            if (!TryUpsertPackLine(lines, "incompatibleResourcePacks", packId, false))
                return "options.txt 的 incompatibleResourcePacks 格式无法解析，请在游戏里手动启用 PCL_ModLang_Vanilla.zip";

            File.WriteAllLines(optionsPath, lines, new UTF8Encoding(false));
            return null;
        }
        catch (Exception ex)
        {
            return "资源包已生成，但自动启用失败：" + ex.Message;
        }
    }

    private static bool TryUpsertPackLine(List<string> lines, string key, string packId, bool includeVanilla)
    {
        int index = lines.FindIndex(line => line.StartsWith(key + ":", StringComparison.Ordinal));
        if (index < 0)
        {
            var created = new JsonArray();
            if (includeVanilla) created.Add(JsonValue.Create("vanilla"));
            created.Add(JsonValue.Create(packId));
            lines.Add(key + ":" + created.ToJsonString());
            return true;
        }

        string json = lines[index].Substring(key.Length + 1).Trim();
        JsonArray? parsed;
        try
        {
            parsed = JsonNode.Parse(json) as JsonArray;
        }
        catch
        {
            return false;
        }
        if (parsed is null) return false;

        bool Has(string id)
        {
            foreach (JsonNode? node in parsed)
            {
                try
                {
                    if (node?.GetValue<string>() == id) return true;
                }
                catch
                {
                    // 非字符串元素忽略；只要不是结构损坏，仍可继续补我们的项。
                }
            }
            return false;
        }

        if (includeVanilla && !Has("vanilla")) parsed.Insert(0, JsonValue.Create("vanilla"));
        if (!Has(packId)) parsed.Add(JsonValue.Create(packId));
        lines[index] = key + ":" + parsed.ToJsonString();
        return true;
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
        int totalBatches = Math.Max(1, CountBatches(pending, chain.MaxBatchChars, chain.MaxBatchItems));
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
            if (batch.Count >= chain.MaxBatchItems || (batch.Count > 0 && chars + item.Shielded.Length + 3 > chain.MaxBatchChars))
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

    private static int CountBatches(List<PendingValue> pending, int maxChars, int maxItems)
    {
        int batches = 0;
        int chars = 0;
        int count = 0;
        foreach (var item in pending)
        {
            if (count >= maxItems || (count > 0 && chars + item.Shielded.Length + 3 > maxChars))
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

    private static string BuildWenyanSummary(ModLangRunResult result, VanillaLzhSource? vanilla)
    {
        var builder = new StringBuilder();
        builder.AppendLine("文言文彩蛋（lzh → 简体）：");
        builder.AppendLine($"处理 {result.LzhFilesWritten} 个语言文件，转换 {result.LzhStrings} 条文本；失败 {result.ModsFailed} 个。");
        builder.AppendLine(vanilla is null
            ? "MC 本体：未找到 lzh.json（该版本低于 1.17，或资源文件不完整）。"
            : vanilla.Kind == "asset"
                ? $"MC 本体：已生成资源包 PCL_ModLang_Vanilla.zip（资源索引 {vanilla.IndexId}），并尝试自动启用。"
                : $"MC 本体：已写回 {Path.GetFileName(vanilla.JarPath)}");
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
