using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PCL.Download.Worlds.Nbt;
using PCL.Download.Worlds.Translation;

namespace PCL.Download.Worlds;

public sealed class WorldTranslationProgress
{
    public int Done { get; set; }
    public int Total { get; set; }
    public string Stage { get; set; } = "";
}

/// <summary>
/// 存档文字扫描与翻译。只改白名单字段里的汉字片段，其余字节原样保留；
/// 默认复制出一份副本再改，原存档不写。
/// </summary>
public static class WorldTextScanner
{
    private static readonly string[] CommandBlockIds =
    [
        "minecraft:command_block",
        "minecraft:chain_command_block",
        "minecraft:repeating_command_block"
    ];

    public static WorldScanResult Scan(string worldDirectory, WorldTextOptions options, int maxSamples = 300)
    {
        var result = new WorldScanResult();
        if (!ValidateWorld(worldDirectory, result.Warnings)) return result;

        foreach (var regionPath in EnumerateRegionFiles(worldDirectory))
        {
            try
            {
                using var region = RegionFile.Open(regionPath);
                foreach (var (x, z) in region.EnumerateChunks())
                {
                    var chunk = region.ReadChunk(x, z);
                    if (chunk is null) continue;
                    foreach (var node in CollectNodes(chunk, options))
                    {
                        result.Counts[node.Category] =
                            result.Counts.GetValueOrDefault(node.Category) + 1;
                        if (result.Samples.Count < maxSamples)
                        {
                            result.Samples.Add(new WorldTextItem
                            {
                                Category = node.Category,
                                SourceFile = Path.GetFileName(regionPath),
                                ChunkX = x,
                                ChunkZ = z,
                                Original = node.Node.Value
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"{Path.GetFileName(regionPath)}：{ex.Message}");
            }
        }

        foreach (var playerFile in EnumeratePlayerData(worldDirectory))
        {
            try
            {
                var nbt = NbtIO.ReadFile(playerFile, gzip: true);
                foreach (var node in CollectNodes(nbt, options))
                {
                    result.Counts[node.Category] = result.Counts.GetValueOrDefault(node.Category) + 1;
                    if (result.Samples.Count < maxSamples)
                    {
                        result.Samples.Add(new WorldTextItem
                        {
                            Category = node.Category,
                            SourceFile = Path.Combine("playerdata", Path.GetFileName(playerFile)),
                            Original = node.Node.Value
                        });
                    }
                }
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"playerdata/{Path.GetFileName(playerFile)}：{ex.Message}");
            }
        }

        if (options.Has(WorldTextCategories.Scoreboards))
        {
            foreach (var node in CollectScoreboardNodes(worldDirectory, result.Warnings))
            {
                result.Counts[WorldTextCategory.Scoreboard] =
                    result.Counts.GetValueOrDefault(WorldTextCategory.Scoreboard) + 1;
                if (result.Samples.Count < maxSamples)
                {
                    result.Samples.Add(new WorldTextItem
                    {
                        Category = WorldTextCategory.Scoreboard,
                        SourceFile = Path.Combine("data", "scoreboard.dat"),
                        Original = node.Value
                    });
                }
            }
        }

        return result;
    }

    public static async Task<WorldTranslationReport> TranslateAsync(
        string worldDirectory,
        WorldTextOptions options,
        ITextTranslator translator,
        IProgress<WorldTranslationProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var report = new WorldTranslationReport();
        if (!ValidateWorld(worldDirectory, report.Warnings)) return report;

        var target = worldDirectory;
        if (options.CopyWorld)
        {
            progress?.Report(new WorldTranslationProgress { Stage = "复制存档……" });
            var suffix = string.IsNullOrWhiteSpace(options.OutputSuffix)
                ? options.TargetLanguage.Replace('/', '-')
                : options.OutputSuffix!;
            target = CopyWorld(worldDirectory, suffix);
            report.OutputWorld = target;
        }

        var scan = Scan(target, options, maxSamples: 0);
        foreach (var warning in scan.Warnings) report.Warnings.Add(warning);

        var total = scan.Total;
        var done = 0;
        progress?.Report(new WorldTranslationProgress { Stage = "翻译中……", Total = total });

        // 区域文件
        foreach (var regionPath in EnumerateRegionFiles(target))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var region = RegionFile.Open(regionPath);
                var regionDirty = false;
                foreach (var (x, z) in region.EnumerateChunks().ToList())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var chunk = region.ReadChunk(x, z);
                    if (chunk is null) continue;
                    var nodes = CollectNodes(chunk, options);
                    if (nodes.Count == 0) continue;

                    var chunkDirty = false;
                    foreach (var node in nodes)
                    {
                        var changed = await TranslateNodeAsync(
                            node,
                            Path.GetFileName(regionPath),
                            x,
                            z,
                            translator,
                            report,
                            cancellationToken).ConfigureAwait(false);
                        chunkDirty |= changed;
                        done++;
                        progress?.Report(new WorldTranslationProgress
                        {
                            Stage = "翻译中……",
                            Done = done,
                            Total = total
                        });
                    }

                    if (chunkDirty)
                    {
                        region.SetChunk(x, z, chunk);
                        regionDirty = true;
                    }
                }

                if (regionDirty) region.Save();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                report.Warnings.Add($"{Path.GetFileName(regionPath)}：{ex.Message}");
            }
        }

        // 玩家数据
        foreach (var playerFile in EnumeratePlayerData(target))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var nbt = NbtIO.ReadFile(playerFile, gzip: true);
                var nodes = CollectNodes(nbt, options);
                var changed = false;
                foreach (var node in nodes)
                {
                    changed |= await TranslateNodeAsync(
                        node,
                        Path.Combine("playerdata", Path.GetFileName(playerFile)),
                        -1,
                        -1,
                        translator,
                        report,
                        cancellationToken).ConfigureAwait(false);
                    done++;
                    progress?.Report(new WorldTranslationProgress { Stage = "翻译中……", Done = done, Total = total });
                }
                if (changed) NbtIO.WriteFile(playerFile, nbt, gzip: true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                report.Warnings.Add($"playerdata/{Path.GetFileName(playerFile)}：{ex.Message}");
            }
        }

        // 计分板
        if (options.Has(WorldTextCategories.Scoreboards))
        {
            var scoreboardPath = Path.Combine(target, "data", "scoreboard.dat");
            if (File.Exists(scoreboardPath))
            {
                try
                {
                    var nbt = NbtIO.ReadFile(scoreboardPath, gzip: true);
                    var changed = false;
                    foreach (var node in CollectScoreboardNodes(target, report.Warnings, nbt))
                    {
                        changed |= await TranslateNodeAsync(
                            (node, WorldTextCategory.Scoreboard, false),
                            Path.Combine("data", "scoreboard.dat"),
                            -1,
                            -1,
                            translator,
                            report,
                            cancellationToken).ConfigureAwait(false);
                        done++;
                        progress?.Report(new WorldTranslationProgress { Stage = "翻译中……", Done = done, Total = total });
                    }
                    if (changed) NbtIO.WriteFile(scoreboardPath, nbt, gzip: true);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    report.Warnings.Add($"data/scoreboard.dat：{ex.Message}");
                }
            }
        }

        progress?.Report(new WorldTranslationProgress { Stage = "完成", Done = done, Total = total });
        return report;
    }

    private static async Task<bool> TranslateNodeAsync(
        (NbtString Node, WorldTextCategory Category, bool Plain) node,
        string sourceFile,
        int chunkX,
        int chunkZ,
        ITextTranslator translator,
        WorldTranslationReport report,
        CancellationToken cancellationToken)
    {
        report.Total++;
        var original = node.Node.Value;

        string translated;
        try
        {
            translated = node.Plain
                ? await ChineseText.TranslatePlainAsync(
                    original,
                    (text, token) => translator.TranslateAsync(text, token),
                    cancellationToken).ConfigureAwait(false)
                : await ChineseText.TranslateJsonAsync(
                    original,
                    (text, token) => translator.TranslateAsync(text, token),
                    cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            report.Failed++;
            report.Failures.Add($"{sourceFile}：{ex.Message}");
            return false;
        }

        if (string.Equals(translated, original, StringComparison.Ordinal))
        {
            // 繁简互转是字形级替换：原文本来就全是目标字形时，结果当然和原文一样，
            // 这属于「无需翻译」，不是失败。只有原文里确实含可转换字形、却一个字都没变，
            // 才算真正的失败（字表没覆盖到）。
            if (IsOfflineChinese(translator.Id))
            {
                if (!ChineseText.HasConvertibleHan(original, translator.Id == "zh-Hant"))
                {
                    report.Unchanged++;
                    return false;
                }
                report.Failed++;
                report.Failures.Add($"{sourceFile}：未能转换「{Truncate(original)}」");
                return false;
            }

            if (ChineseText.ContainsHan(original))
            {
                report.Failed++;
                report.Failures.Add($"{sourceFile}：未能翻译「{Truncate(original)}」");
            }
            else
            {
                report.Unchanged++;
            }
            return false;
        }

        node.Node.Value = translated;
        report.Translated++;
        if (report.Samples.Count < 100)
        {
            report.Samples.Add(new WorldTextItem
            {
                Category = node.Category,
                SourceFile = sourceFile,
                ChunkX = chunkX,
                ChunkZ = chunkZ,
                Original = original,
                Translation = translated
            });
        }
        return true;
    }

    private static string Truncate(string text) => text.Length <= 60 ? text : text[..60] + "…";

    /// <summary>是否为简繁离线字形转换（不是在线机翻）。</summary>
    private static bool IsOfflineChinese(string id) => id is "zh-Hans" or "zh-Hant";

    private static List<(NbtString Node, WorldTextCategory Category, bool Plain)> CollectNodes(
        NbtCompound root,
        WorldTextOptions options)
    {
        var found = new List<(NbtString, WorldTextCategory, bool)>();

        void Add(NbtString? node, WorldTextCategory category, bool plain)
        {
            if (node is null || string.IsNullOrWhiteSpace(node.Value)) return;
            if (!ChineseText.ContainsHan(node.Value)) return;
            found.Add((node, category, plain));
        }

        foreach (var compound in root.Descendants())
        {
            var id = compound.GetString("id");
            if (id is not null)
            {
                if (options.Has(WorldTextCategories.Signs) && IsSign(id))
                {
                    AddMessages(compound.Get("front_text"), add: node => Add(node, WorldTextCategory.Sign, false));
                    AddMessages(compound.Get("back_text"), add: node => Add(node, WorldTextCategory.Sign, false));
                    for (var i = 1; i <= 4; i++)
                        Add(compound.Get($"Text{i}") as NbtString, WorldTextCategory.Sign, false);
                    Add(compound.Get("Text") as NbtString, WorldTextCategory.Sign, false);
                }
                else if (options.Has(WorldTextCategories.CommandBlocks) && CommandBlockIds.Contains(id))
                {
                    Add(compound.Get("Command") as NbtString, WorldTextCategory.CommandBlock, true);
                }
            }

            if (options.Has(WorldTextCategories.Books) && compound.Get("pages") is NbtList pages)
            {
                foreach (var page in pages.Strings()) Add(page, WorldTextCategory.Book, false);
            }

            if (options.Has(WorldTextCategories.Items) && compound.Get("display") is NbtCompound display)
            {
                Add(display.Get("Name") as NbtString, WorldTextCategory.Item, false);
                if (display.Get("Lore") is NbtList lore)
                    foreach (var line in lore.Strings()) Add(line, WorldTextCategory.Item, false);
            }

            if (options.Has(WorldTextCategories.Entities) && compound.Get("CustomName") is NbtString customName)
                Add(customName, WorldTextCategory.Entity, false);
        }

        return found;
    }

    private static void AddMessages(NbtTag? textCompound, Action<NbtString> add)
    {
        if (textCompound is not NbtCompound text) return;
        if (text.Get("messages") is not NbtList messages) return;
        foreach (var message in messages.Strings()) add(message);
    }

    private static bool IsSign(string id)
        => id is "minecraft:sign" or "minecraft:hanging_sign" or "minecraft:wall_hanging_sign"
           || id.EndsWith("_sign", StringComparison.Ordinal)
           || id.EndsWith("_hanging_sign", StringComparison.Ordinal);

    private static List<NbtString> CollectScoreboardNodes(
        string worldDirectory,
        List<string> warnings,
        NbtCompound? loaded = null)
    {
        var result = new List<NbtString>();
        try
        {
            var path = Path.Combine(worldDirectory, "data", "scoreboard.dat");
            if (loaded is null && !File.Exists(path)) return result;
            var nbt = loaded ?? NbtIO.ReadFile(path, gzip: true);
            if (nbt.Get("Data") is not NbtCompound data) return result;
            if (data.Get("Objectives") is not NbtList objectives) return result;
            foreach (var objective in objectives.Items.OfType<NbtCompound>())
                if (objective.Get("DisplayName") is NbtString displayName && ChineseText.ContainsHan(displayName.Value))
                    result.Add(displayName);
        }
        catch (Exception ex)
        {
            warnings.Add($"data/scoreboard.dat：{ex.Message}");
        }
        return result;
    }

    private static IEnumerable<string> EnumerateRegionFiles(string worldDirectory)
    {
        if (!Directory.Exists(worldDirectory)) return [];
        return Directory.EnumerateFiles(worldDirectory, "*.mca", SearchOption.AllDirectories);
    }

    private static IEnumerable<string> EnumeratePlayerData(string worldDirectory)
    {
        var directory = Path.Combine(worldDirectory, "playerdata");
        return Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "*.dat") : [];
    }

    /// <summary>校验目录是否为可用存档（level.dat 存在、未被游戏占用），不通过时把原因写入 warnings。</summary>
    public static bool ValidateWorld(string worldDirectory, List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(worldDirectory) || !Directory.Exists(worldDirectory))
        {
            warnings.Add("存档目录不存在。");
            return false;
        }
        if (!File.Exists(Path.Combine(worldDirectory, "level.dat")))
        {
            warnings.Add("这不是一个 Java 版存档（缺少 level.dat）。");
            return false;
        }

        var sessionLock = Path.Combine(worldDirectory, "session.lock");
        if (File.Exists(sessionLock))
        {
            try
            {
                using var stream = new FileStream(sessionLock, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                warnings.Add("存档正被游戏占用（session.lock 被锁定），请先完全退出游戏。");
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                warnings.Add("没有权限访问该存档目录。");
                return false;
            }
        }
        return true;
    }

    /// <summary>复制整个存档目录，跳过 <c>session.lock</c>；重名时追加序号。</summary>
    public static string CopyWorld(string worldDirectory, string suffix)
    {
        var trimmed = worldDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(trimmed) ?? ".";
        var name = Path.GetFileName(trimmed);
        var target = Path.Combine(parent, $"{name}-{suffix}");
        var index = 2;
        while (Directory.Exists(target)) target = Path.Combine(parent, $"{name}-{suffix}-{index++}");
        CopyDirectory(trimmed, target);
        return target;
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            if (string.Equals(Path.GetFileName(file), "session.lock", StringComparison.OrdinalIgnoreCase)) continue;
            File.Copy(file, Path.Combine(target, Path.GetFileName(file)), overwrite: false);
        }
        foreach (var directory in Directory.EnumerateDirectories(source))
            CopyDirectory(directory, Path.Combine(target, Path.GetFileName(directory)));
    }
}
