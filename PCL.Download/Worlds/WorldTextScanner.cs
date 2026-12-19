using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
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

    private static readonly UTF8Encoding Utf8NoBom = new(false);

    public static WorldScanResult Scan(string worldDirectory, WorldTextOptions options, int maxSamples = 300)
    {
        var result = new WorldScanResult();
        if (!ValidateWorld(worldDirectory, result.Warnings)) return result;

        void AddNode((NbtString Node, WorldTextCategory Category, bool CommandText) node, string sourceFile, int chunkX, int chunkZ)
        {
            result.Counts[node.Category] = result.Counts.GetValueOrDefault(node.Category) + 1;
            if (result.Samples.Count >= maxSamples) return;
            result.Samples.Add(new WorldTextItem
            {
                Category = node.Category,
                SourceFile = sourceFile,
                ChunkX = chunkX,
                ChunkZ = chunkZ,
                Original = node.Node.Value
            });
        }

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
                        AddNode(node, Path.GetFileName(regionPath), x, z);
                }
            }
            catch (Exception ex)
            {
                result.Warnings.Add($"{Path.GetFileName(regionPath)}：{ex.Message}");
            }
        }

        foreach (var playerFile in EnumeratePlayerData(worldDirectory))
            ScanNbtFile(playerFile, Path.Combine("playerdata", Path.GetFileName(playerFile)), options, result, maxSamples, includeLevelText: false);

        // level.dat：单人玩家数据（Data.Player 里的物品等）+ 存档名 / Boss 栏
        ScanNbtFile(Path.Combine(worldDirectory, "level.dat"), "level.dat", options, result, maxSamples, includeLevelText: true);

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

        // 命令存储（data/command_storage_*.dat）里的物品名称 / 说明等
        foreach (var storagePath in EnumerateCommandStorageFiles(worldDirectory))
            ScanNbtFile(storagePath, Path.Combine("data", Path.GetFileName(storagePath)), options, result, maxSamples, includeLevelText: false);

        // 结构文件（generated / data 下的 *.nbt）里的告示牌、物品等
        foreach (var structurePath in EnumerateStructureFiles(worldDirectory))
            ScanNbtFile(structurePath, Path.GetRelativePath(worldDirectory, structurePath), options, result, maxSamples, includeLevelText: false);

        // 数据包：函数（.mcfunction）与文本文件（.json / .mcmeta / .txt）
        if (options.Has(WorldTextCategories.DataPacks))
        {
            var packRoot = Path.Combine(worldDirectory, "datapacks");
            foreach (var path in EnumerateDataPackTextFiles(worldDirectory))
            {
                var relative = Path.Combine("datapacks", Path.GetRelativePath(packRoot, path));
                try
                {
                    var text = ReadTextFile(path);
                    if (!ChineseText.ContainsHan(text)) continue;
                    result.Counts[WorldTextCategory.DataPack] =
                        result.Counts.GetValueOrDefault(WorldTextCategory.DataPack) + 1;
                    if (result.Samples.Count < maxSamples)
                    {
                        result.Samples.Add(new WorldTextItem
                        {
                            Category = WorldTextCategory.DataPack,
                            SourceFile = relative,
                            Original = Digest(text)
                        });
                    }
                }
                catch (Exception ex)
                {
                    result.Warnings.Add($"{relative}：{ex.Message}");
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

        var run = new TranslationRun(translator, report, progress, scan.Total, cancellationToken);
        progress?.Report(new WorldTranslationProgress { Stage = "翻译中……", Total = scan.Total });

        // 区域文件
        foreach (var regionPath in EnumerateRegionFiles(target))
        {
            run.ThrowIfCancelled();
            try
            {
                using var region = RegionFile.Open(regionPath);
                var regionDirty = false;
                foreach (var (x, z) in region.EnumerateChunks().ToList())
                {
                    run.ThrowIfCancelled();
                    var chunk = region.ReadChunk(x, z);
                    if (chunk is null) continue;
                    var nodes = CollectNodes(chunk, options);
                    if (nodes.Count == 0) continue;

                    var chunkDirty = false;
                    foreach (var node in nodes)
                    {
                        chunkDirty |= await run.TranslateNodeAsync(
                            node,
                            Path.GetFileName(regionPath),
                            x,
                            z).ConfigureAwait(false);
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
            run.ThrowIfCancelled();
            await TranslateNbtFileAsync(
                playerFile,
                Path.Combine("playerdata", Path.GetFileName(playerFile)),
                options,
                includeLevelText: false,
                run).ConfigureAwait(false);
        }

        // level.dat：单人玩家数据 + 存档名 / Boss 栏
        await TranslateNbtFileAsync(
            Path.Combine(target, "level.dat"),
            "level.dat",
            options,
            includeLevelText: true,
            run).ConfigureAwait(false);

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
                        changed |= await run.TranslateNodeAsync(
                            (node, WorldTextCategory.Scoreboard, false),
                            Path.Combine("data", "scoreboard.dat")).ConfigureAwait(false);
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

        // 命令存储
        foreach (var storagePath in EnumerateCommandStorageFiles(target))
        {
            run.ThrowIfCancelled();
            await TranslateNbtFileAsync(
                storagePath,
                Path.Combine("data", Path.GetFileName(storagePath)),
                options,
                includeLevelText: false,
                run).ConfigureAwait(false);
        }

        // 结构文件
        foreach (var structurePath in EnumerateStructureFiles(target))
        {
            run.ThrowIfCancelled();
            await TranslateNbtFileAsync(
                structurePath,
                Path.GetRelativePath(target, structurePath),
                options,
                includeLevelText: false,
                run).ConfigureAwait(false);
        }

        // 数据包文本文件
        if (options.Has(WorldTextCategories.DataPacks))
        {
            var packRoot = Path.Combine(target, "datapacks");
            foreach (var path in EnumerateDataPackTextFiles(target))
            {
                run.ThrowIfCancelled();
                var relative = Path.Combine("datapacks", Path.GetRelativePath(packRoot, path));
                var commandText = string.Equals(Path.GetExtension(path), ".mcfunction", StringComparison.OrdinalIgnoreCase);
                try
                {
                    await run.TranslateFileAsync(path, relative, commandText).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    report.Warnings.Add($"{relative}：{ex.Message}");
                }
            }
        }

        progress?.Report(new WorldTranslationProgress { Stage = "完成", Done = run.Done, Total = scan.Total });
        return report;
    }

    private static async Task TranslateNbtFileAsync(
        string path,
        string sourceLabel,
        WorldTextOptions options,
        bool includeLevelText,
        TranslationRun run)
    {
        if (!File.Exists(path)) return;
        try
        {
            var nbt = NbtIO.ReadFile(path, gzip: true);
            var nodes = CollectNodes(nbt, options);
            if (includeLevelText) nodes.AddRange(CollectLevelTextNodes(nbt, options));
            var changed = false;
            foreach (var node in nodes)
            {
                changed |= await run.TranslateNodeAsync(node, sourceLabel).ConfigureAwait(false);
            }
            if (changed) NbtIO.WriteFile(path, nbt, gzip: true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            run.Warn($"{sourceLabel}：{ex.Message}");
        }
    }

    private static void ScanNbtFile(
        string path,
        string sourceLabel,
        WorldTextOptions options,
        WorldScanResult result,
        int maxSamples,
        bool includeLevelText)
    {
        if (!File.Exists(path)) return;
        try
        {
            var nbt = NbtIO.ReadFile(path, gzip: true);
            var nodes = CollectNodes(nbt, options);
            if (includeLevelText) nodes.AddRange(CollectLevelTextNodes(nbt, options));
            foreach (var node in nodes)
            {
                result.Counts[node.Category] = result.Counts.GetValueOrDefault(node.Category) + 1;
                if (result.Samples.Count < maxSamples)
                {
                    result.Samples.Add(new WorldTextItem
                    {
                        Category = node.Category,
                        SourceFile = sourceLabel,
                        Original = node.Node.Value
                    });
                }
            }
        }
        catch (Exception ex)
        {
            result.Warnings.Add($"{sourceLabel}：{ex.Message}");
        }
    }

    /// <summary>一次翻译任务：共享进度、报告计数，并按节点 / 文本文件分别处理。</summary>
    private sealed class TranslationRun(
        ITextTranslator translator,
        WorldTranslationReport report,
        IProgress<WorldTranslationProgress>? progress,
        int total,
        CancellationToken cancellationToken)
    {
        private int _done;

        public int Done => _done;

        public void ThrowIfCancelled() => cancellationToken.ThrowIfCancellationRequested();

        public void Warn(string warning) => report.Warnings.Add(warning);

        private void Advance()
        {
            _done++;
            progress?.Report(new WorldTranslationProgress
            {
                Stage = "翻译中……",
                Done = _done,
                Total = total
            });
        }

        public async Task<bool> TranslateNodeAsync(
            (NbtString Node, WorldTextCategory Category, bool CommandText) node,
            string sourceFile,
            int chunkX = -1,
            int chunkZ = -1)
        {
            report.Total++;
            var original = node.Node.Value;

            // 命令类文本（命令方块命令、数据包函数）为防止误改命令，只支持简繁离线字形互转
            if (node.CommandText && !IsOfflineChinese(translator.Id))
            {
                report.Skipped++;
                Advance();
                return false;
            }

            string translated;
            try
            {
                translated = node.CommandText
                    ? await ChineseText.TranslateCommandTextAsync(original, translator.TranslateAsync, cancellationToken).ConfigureAwait(false)
                    : await ChineseText.TranslateJsonAsync(original, translator.TranslateAsync, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                report.Failed++;
                report.Failures.Add($"{sourceFile}：{ex.Message}");
                Advance();
                return false;
            }

            var changed = RecordResult(original, translated, node.Category, sourceFile, chunkX, chunkZ, digest: false);
            if (changed) node.Node.Value = translated;
            Advance();
            return changed;
        }

        /// <summary>翻译数据包里的文本文件；内容没有汉字时不计数也不改写文件。</summary>
        public async Task TranslateFileAsync(string path, string relativePath, bool commandText)
        {
            var bytes = File.ReadAllBytes(path);
            var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
            var original = Utf8NoBom.GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
            if (!ChineseText.ContainsHan(original)) return;

            report.Total++;
            if (commandText && !IsOfflineChinese(translator.Id))
            {
                report.Skipped++;
                Advance();
                return;
            }

            string translated;
            try
            {
                translated = commandText
                    ? await ChineseText.TranslateCommandTextAsync(original, translator.TranslateAsync, cancellationToken).ConfigureAwait(false)
                    : await ChineseText.TranslateJsonAsync(original, translator.TranslateAsync, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                report.Failed++;
                report.Failures.Add($"{relativePath}：{ex.Message}");
                Advance();
                return;
            }

            var changed = RecordResult(original, translated, WorldTextCategory.DataPack, relativePath, -1, -1, digest: true);
            if (changed)
            {
                var body = Utf8NoBom.GetBytes(translated);
                if (hasBom)
                {
                    var withBom = new byte[body.Length + 3];
                    withBom[0] = 0xEF;
                    withBom[1] = 0xBB;
                    withBom[2] = 0xBF;
                    Buffer.BlockCopy(body, 0, withBom, 3, body.Length);
                    File.WriteAllBytes(path, withBom);
                }
                else
                {
                    File.WriteAllBytes(path, body);
                }
            }
            Advance();
        }

        private bool RecordResult(
            string original,
            string translated,
            WorldTextCategory category,
            string sourceFile,
            int chunkX,
            int chunkZ,
            bool digest)
        {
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

            report.Translated++;
            if (report.Samples.Count < 100)
            {
                report.Samples.Add(new WorldTextItem
                {
                    Category = category,
                    SourceFile = sourceFile,
                    ChunkX = chunkX,
                    ChunkZ = chunkZ,
                    Original = digest ? Digest(original) : original,
                    Translation = digest ? Digest(translated) : translated
                });
            }
            return true;
        }
    }

    private static string Truncate(string text)
    {
        var flat = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return flat.Length <= 60 ? flat : flat[..60] + "…";
    }

    /// <summary>取第一行含汉字的文本作为示例，避免把整份文件贴进报告。</summary>
    private static string Digest(string text)
    {
        var line = "";
        foreach (var candidate in text.Split('\n'))
        {
            if (!ChineseText.ContainsHan(candidate)) continue;
            line = candidate.Trim();
            break;
        }
        if (line.Length == 0) line = text.Trim();
        return line.Length <= 100 ? line : line[..100] + "…";
    }

    /// <summary>是否为简繁离线字形转换（不是在线机翻）。</summary>
    private static bool IsOfflineChinese(string id) => id is "zh-Hans" or "zh-Hant";

    private static List<(NbtString Node, WorldTextCategory Category, bool CommandText)> CollectNodes(
        NbtCompound root,
        WorldTextOptions options)
    {
        var found = new List<(NbtString, WorldTextCategory, bool)>();

        void Add(NbtString? node, WorldTextCategory category, bool commandText)
        {
            if (node is null || string.IsNullOrWhiteSpace(node.Value)) return;
            if (!ChineseText.ContainsHan(node.Value)) return;
            found.Add((node, category, commandText));
        }

        void AddSign(NbtCompound compound)
        {
            if (!options.Has(WorldTextCategories.Signs)) return;
            AddMessages(compound.Get("front_text"), node => Add(node, WorldTextCategory.Sign, false));
            AddMessages(compound.Get("back_text"), node => Add(node, WorldTextCategory.Sign, false));
            for (var i = 1; i <= 4; i++)
                Add(compound.Get($"Text{i}") as NbtString, WorldTextCategory.Sign, false);
            Add(compound.Get("Text") as NbtString, WorldTextCategory.Sign, false);
        }

        foreach (var compound in root.Descendants())
        {
            var id = compound.GetString("id");
            if (id is not null)
            {
                if (IsSign(id))
                {
                    AddSign(compound);
                }
                else if (options.Has(WorldTextCategories.CommandBlocks) && CommandBlockIds.Contains(id))
                {
                    Add(compound.Get("Command") as NbtString, WorldTextCategory.CommandBlock, true);
                    Add(compound.Get("LastOutput") as NbtString, WorldTextCategory.CommandBlock, false);
                }
            }
            else if (LooksLikeSign(compound))
            {
                // 物品形式的告示牌（give 的 BlockEntityTag）通常不带 id 字段
                AddSign(compound);
            }

            if (options.Has(WorldTextCategories.Books) && compound.Get("pages") is NbtList pages)
            {
                foreach (var page in pages.Strings()) Add(page, WorldTextCategory.Book, false);
                // 成书的标题（纯文本字符串，JSON 解析失败会按纯文本兜底）
                Add(compound.Get("title") as NbtString, WorldTextCategory.Book, false);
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

    /// <summary>level.dat 里不属于方块 / 物品的界面文字：存档名与 Boss 栏名称。</summary>
    private static List<(NbtString Node, WorldTextCategory Category, bool CommandText)> CollectLevelTextNodes(
        NbtCompound root,
        WorldTextOptions options)
    {
        var found = new List<(NbtString, WorldTextCategory, bool)>();
        if (!options.Has(WorldTextCategories.LevelTexts)) return found;
        if (root.Get("Data") is not NbtCompound data) return found;

        void Add(NbtString? node)
        {
            if (node is null || string.IsNullOrWhiteSpace(node.Value)) return;
            if (!ChineseText.ContainsHan(node.Value)) return;
            found.Add((node, WorldTextCategory.LevelText, false));
        }

        Add(data.Get("LevelName") as NbtString);
        if (data.Get("CustomBossEvents") is NbtCompound events)
        {
            foreach (var child in events.Children)
                if (child.Value is NbtCompound bossEvent)
                    Add(bossEvent.Get("Name") as NbtString);
        }
        return found;
    }

    private static void AddMessages(NbtTag? textCompound, Action<NbtString> add)
    {
        if (textCompound is not NbtCompound text) return;
        if (text.Get("messages") is not NbtList messages) return;
        foreach (var message in messages.Strings()) add(message);
    }

    private static bool LooksLikeSign(NbtCompound compound)
    {
        if (compound.Get("front_text") is NbtCompound || compound.Get("back_text") is NbtCompound) return true;
        for (var i = 1; i <= 4; i++)
            if (compound.Get($"Text{i}") is NbtString) return true;
        return false;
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

    private static IEnumerable<string> EnumerateCommandStorageFiles(string worldDirectory)
    {
        var directory = Path.Combine(worldDirectory, "data");
        return Directory.Exists(directory) ? Directory.EnumerateFiles(directory, "command_storage_*.dat") : [];
    }

    private static IEnumerable<string> EnumerateStructureFiles(string worldDirectory)
    {
        var files = new List<string>();
        foreach (var folder in new[]
                 {
                     Path.Combine(worldDirectory, "generated"),
                     Path.Combine(worldDirectory, "structures"),
                     Path.Combine(worldDirectory, "data")
                 })
        {
            if (!Directory.Exists(folder)) continue;
            foreach (var path in Directory.EnumerateFiles(folder, "*.nbt", SearchOption.AllDirectories))
                files.Add(path);
        }
        return files;
    }

    private static IEnumerable<string> EnumerateDataPackTextFiles(string worldDirectory)
    {
        var root = Path.Combine(worldDirectory, "datapacks");
        if (!Directory.Exists(root)) return [];
        var files = new List<string>();
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (!IsDataPackTextExtension(Path.GetExtension(path))) continue;
            var relative = Path.GetRelativePath(root, path);
            var hidden = false;
            foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (!segment.StartsWith('.')) continue;
                hidden = true;
                break;
            }
            if (!hidden) files.Add(path);
        }
        return files;
    }

    private static bool IsDataPackTextExtension(string extension)
        => extension.Equals(".mcfunction", StringComparison.OrdinalIgnoreCase)
           || extension.Equals(".json", StringComparison.OrdinalIgnoreCase)
           || extension.Equals(".mcmeta", StringComparison.OrdinalIgnoreCase)
           || extension.Equals(".txt", StringComparison.OrdinalIgnoreCase);

    private static string ReadTextFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        return Utf8NoBom.GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0));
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