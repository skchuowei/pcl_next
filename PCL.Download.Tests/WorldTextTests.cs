using PCL.Download.Worlds;
using PCL.Download.Worlds.Nbt;
using PCL.Download.Worlds.Translation;

namespace PCL.Download.Tests;

public class NbtTests
{
    [Fact]
    public void 往返_基本类型与嵌套()
    {
        var root = new NbtCompound();
        root.Set("byte", new NbtByte(-3));
        root.Set("short", new NbtShort(-1234));
        root.Set("int", new NbtInt(int.MinValue));
        root.Set("long", new NbtLong(long.MaxValue));
        root.Set("float", new NbtFloat(1.5f));
        root.Set("double", new NbtDouble(2.25));
        root.Set("text", new NbtString("你好世界"));

        var list = new NbtList(NbtIO.TagInt);
        list.Items.Add(new NbtInt(1));
        list.Items.Add(new NbtInt(-2));
        root.Set("list", list);

        root.Set("ints", new NbtIntArray([1, -2, 3]));
        root.Set("longs", new NbtLongArray([4, -5]));
        root.Set("bytes", new NbtByteArray([0, 1, 255]));

        var nested = new NbtCompound();
        nested.Set("x", new NbtString("y"));
        root.Set("nested", nested);

        using var stream = new MemoryStream();
        NbtIO.Write(stream, root, "root");
        stream.Position = 0;
        var read = NbtIO.Read(stream);

        Assert.Equal(-3, ((NbtByte)read.Get("byte")!).Value);
        Assert.Equal(-1234, ((NbtShort)read.Get("short")!).Value);
        Assert.Equal(int.MinValue, ((NbtInt)read.Get("int")!).Value);
        Assert.Equal(long.MaxValue, ((NbtLong)read.Get("long")!).Value);
        Assert.Equal(1.5f, ((NbtFloat)read.Get("float")!).Value);
        Assert.Equal(2.25, ((NbtDouble)read.Get("double")!).Value);
        Assert.Equal("你好世界", read.GetString("text"));
        Assert.Equal(2, ((NbtList)read.Get("list")!).Items.Count);
        Assert.Equal([1, -2, 3], ((NbtIntArray)read.Get("ints")!).Value);
        Assert.Equal([4L, -5L], ((NbtLongArray)read.Get("longs")!).Value);
        Assert.Equal([0, 1, 255], ((NbtByteArray)read.Get("bytes")!).Value);
        Assert.Equal("y", ((NbtCompound)read.Get("nested")!).GetString("x"));
    }

    [Fact]
    public void 字符串_含emoji与代理对()
    {
        var text = "建筑👍完成";
        var root = new NbtCompound();
        root.Set("t", new NbtString(text));

        using var stream = new MemoryStream();
        NbtIO.Write(stream, root);
        stream.Position = 0;
        Assert.Equal(text, NbtIO.Read(stream).GetString("t"));
    }

    [Fact]
    public void gzip_往返()
    {
        var path = Path.Combine(Path.GetTempPath(), "pcl-nbt-" + Guid.NewGuid().ToString("n") + ".dat");
        try
        {
            var root = new NbtCompound();
            root.Set("LevelName", new NbtString("世界"));
            NbtIO.WriteFile(path, root, gzip: true);
            Assert.Equal("世界", NbtIO.ReadFile(path, gzip: true).GetString("LevelName"));
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}

public class RegionFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pcl-region-" + Guid.NewGuid().ToString("n"));

    public RegionFileTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (Exception) { /* 忽略清理失败 */ }
    }

    [Fact]
    public void 写入后重新打开可读回()
    {
        var path = Path.Combine(_root, "r.0.0.mca");
        File.WriteAllBytes(path, new byte[8192]);

        var chunk = new NbtCompound();
        chunk.Set("DataVersion", new NbtInt(3953));
        chunk.Set("Status", new NbtString("full"));

        using (var region = RegionFile.Open(path))
        {
            region.SetChunk(3, 5, chunk);
            region.Save();
        }

        using var reopened = RegionFile.Open(path);
        Assert.True(reopened.HasChunk(3, 5));
        var read = reopened.ReadChunk(3, 5);
        Assert.NotNull(read);
        Assert.Equal(3953, ((NbtInt)read!.Get("DataVersion")!).Value);
        Assert.Equal("full", read.GetString("Status"));
        Assert.Single(reopened.EnumerateChunks());
    }
}

public class ChineseTextTests
{
    [Fact]
    public async Task 纯文本_只替换汉字片段_保留命令关键字()
    {
        var result = await ChineseText.TranslatePlainAsync(
            "execute as @a run say 你好 world",
            (_, _) => Task.FromResult<string?>("Hi"));
        Assert.Equal("execute as @a run say Hi world", result);
    }

    [Fact]
    public async Task 纯英文文本_原样返回()
    {
        var result = await ChineseText.TranslatePlainAsync(
            "give @p minecraft:stone 1",
            (_, _) => Task.FromResult<string?>("X"));
        Assert.Equal("give @p minecraft:stone 1", result);
    }

    [Fact]
    public async Task JSON_只改字符串值_保留结构与键名()
    {
        const string json = "{\"text\":\"你好\",\"color\":\"red\",\"extra\":[{\"text\":\"世界\",\"bold\":true}]}";
        var result = await ChineseText.TranslateJsonAsync(
            json,
            (text, _) => Task.FromResult<string?>($"<{text}>"));
        Assert.Contains("\"color\":\"red\"", result);
        Assert.Contains("\"bold\":true", result);
        Assert.Contains("<你好>", result);
        Assert.Contains("<世界>", result);
    }

    [Fact]
    public async Task JSON_翻译键不被改动()
    {
        const string json = "{\"translate\":\"block.minecraft.stone\",\"with\":[{\"text\":\"石头\"}]}";
        var result = await ChineseText.TranslateJsonAsync(
            json,
            (_, _) => Task.FromResult<string?>("Stone"));
        Assert.Contains("block.minecraft.stone", result);
        Assert.Contains("Stone", result);
    }

    [Fact]
    public async Task 非JSON内容按纯文本兜底()
    {
        var result = await ChineseText.TranslateJsonAsync(
            "不是 JSON 的中文",
            (text, _) => Task.FromResult<string?>($"<{text}>"));
        Assert.Equal("<不是> JSON <的中文>", result);
    }

    [Fact]
    public async Task JSON_Unicode转义汉字_也能识别并翻译()
    {
        const string json = """{"text":"\u56de\u61b6\u9304\u5668","color":"red","extra":[{"text":"\u4f7f\u7528\u8aaa\u660e\u66f8"}]}""";
        var result = await ChineseText.TranslateJsonAsync(
            json,
            (text, _) => Task.FromResult<string?>($"<{text}>"));
        Assert.Contains("\"color\":\"red\"", result);
        Assert.Contains("<回憶錄器>", result);
        Assert.Contains("<使用說明書>", result);
    }

    [Fact]
    public async Task 纯文本_Unicode转义汉字_按原反斜杠层数转换()
    {
        var translator = new OfflineChineseTranslator("zh-Hans");
        var single = await ChineseText.TranslatePlainAsync("""\u56de\u61b6\u9304\u5668""", translator.TranslateAsync);
        Assert.Equal("""\u56de\u5fc6\u5f55\u5668""", single);
        var nested = await ChineseText.TranslatePlainAsync("""\\u56de\\u61b6\\u9304\\u5668""", translator.TranslateAsync);
        Assert.Equal("""\\u56de\\u5fc6\\u5f55\\u5668""", nested);
    }

    [Fact]
    public void 可转换字形判定_识别Unicode转义()
    {
        Assert.True(ChineseText.HasConvertibleHan("""\u56de\u61b6\u9304\u5668""", toTraditional: false));
        Assert.False(ChineseText.HasConvertibleHan("""\u56de\u5fc6\u5f55\u5668""", toTraditional: false));
    }

    [Fact]
    public async Task 命令文本_嵌套转义书页_保持反斜杠层数并繁转简()
    {
        const string input = """item replace block 1992 1 1988 container.13 with written_book{pages:['["",{"text":"\\u56de\\u61b6\\u9304\\u5668\\n \\u0020"},{"text":"\\u8a18\\u61b6\\u788e\\u7247","color":"light_purple"}]'],title:"回憶錄器—使用說明書",author:""}""";
        var translator = new OfflineChineseTranslator("zh-Hans");
        var result = await ChineseText.TranslateCommandTextAsync(input, translator.TranslateAsync);
        Assert.Contains("""\\u56de\\u5fc6\\u5f55\\u5668""", result);
        Assert.Contains("""\\u8bb0\\u5fc6\\u788e\\u7247""", result);
        Assert.Contains("""\\u0020""", result);
        Assert.Contains("title:\"回忆录器—使用说明书\"", result);
    }

    [Fact]
    public async Task 命令文本_只翻引号内与注释_保留标识符与点击命令()
    {
        const string input =
            "execute if score 玩家 目標 matches 1 run function 中文:函數\n" +
            "  #指令擴充\n" +
            "tellraw @a [{\"text\":\"你好世界\",\"clickEvent\":{\"action\":\"run_command\",\"value\":\"/function 中文:函數\"}}]\n" +
            "give @p spruce_sign{BlockEntityTag:{Text1:'{\"text\":\"鈴蘭\"}'}}\n" +
            "say 你說什麼";
        var result = await ChineseText.TranslateCommandTextAsync(input, (text, _) => Task.FromResult<string?>($"<{text}>"));

        Assert.Contains("execute if score 玩家 目標 matches 1 run function 中文:函數", result);
        Assert.Contains("  #<指令擴充>", result);
        Assert.Contains("\"text\":\"<你好世界>\"", result);
        Assert.Contains("\"value\":\"/function 中文:函數\"", result);
        Assert.Contains("Text1:'{\"text\":\"<鈴蘭>\"}'", result);
        Assert.Contains("say <你說什麼>", result);
    }

    [Fact]
    public async Task JSON_点击事件_普通命令不改_内嵌tellraw文本翻译()
    {
        const string json = "{\"text\":\"按這裡\",\"clickEvent\":{\"action\":\"run_command\",\"value\":\"/function 中文:函數\"}}";
        var result = await ChineseText.TranslateJsonAsync(
            json,
            (text, _) => Task.FromResult<string?>($"<{text}>"));
        Assert.Contains("<按這裡>", result);
        Assert.Contains("/function 中文:函數", result);

        const string tellraw = "{\"bold\":true,\"clickEvent\":{\"action\":\"run_command\",\"value\":\"/tellraw @s [{\\\"text\\\":\\\"一款講述友情的故事\\\"}]\"}}";
        var result2 = await ChineseText.TranslateJsonAsync(
            tellraw,
            (text, _) => Task.FromResult<string?>($"<{text}>"));
        Assert.Contains("<一款講述友情的故事>", result2);
    }
}

public class ChineseConversionTests
{
    [Fact]
    public void 简转繁_抽样()
    {
        var translator = new OfflineChineseTranslator("zh-Hant");
        Assert.Equal("愛", translator.Convert("爱"));
        Assert.Equal("方塊", translator.Convert("方块"));
        Assert.Equal("歡迎來到伺服器", translator.Convert("欢迎来到服务器"));
    }

    [Fact]
    public void 繁转简_抽样()
    {
        var translator = new OfflineChineseTranslator("zh-Hans");
        Assert.Equal("爱", translator.Convert("愛"));
        Assert.Equal("方块", translator.Convert("方塊"));
        Assert.Equal("服务器", translator.Convert("伺服器"));
    }

    [Fact]
    public void 可转换字形判定_区分本来就已是目标字形()
    {
        // 简体原文要转简体：一个字都不用动
        Assert.False(ChineseText.HasConvertibleHan("欢迎来到服务器", toTraditional: false));
        // 同一句话转繁体：含可转换字形
        Assert.True(ChineseText.HasConvertibleHan("欢迎来到服务器", toTraditional: true));
        // 繁体原文要转简体
        Assert.True(ChineseText.HasConvertibleHan("歡迎來到伺服器", toTraditional: false));
        // 词级差异（伺服器→服务器）没有对应单字也要能识别
        Assert.True(ChineseText.HasConvertibleHan("伺服器", toTraditional: false));
    }

    [Fact]
    public void 英文与符号_完全不变()
    {
        var translator = new OfflineChineseTranslator("zh-Hant");
        Assert.Equal("say hello @a 123!", translator.Convert("say hello @a 123!"));
    }
}

public class WorldTextScannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pcl-worldtext-" + Guid.NewGuid().ToString("n"));

    public WorldTextScannerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (Exception) { /* 忽略清理失败 */ }
    }

    private string WorldPath => Path.Combine(_root, "世界");

    [Fact]
    public void Scan_命中告示牌_命令方块_书与物品()
    {
        CreateWorld();
        var result = WorldTextScanner.Scan(WorldPath, new WorldTextOptions());

        Assert.Equal(1, result.Counts.GetValueOrDefault(WorldTextCategory.Sign));
        Assert.Equal(1, result.Counts.GetValueOrDefault(WorldTextCategory.CommandBlock));
        Assert.Equal(1, result.Counts.GetValueOrDefault(WorldTextCategory.Book));
        Assert.Equal(1, result.Counts.GetValueOrDefault(WorldTextCategory.Item));
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void Scan_只勾选告示牌时只统计告示牌()
    {
        CreateWorld();
        var result = WorldTextScanner.Scan(WorldPath, new WorldTextOptions { Categories = WorldTextCategories.Signs });
        Assert.Equal(1, result.Counts.GetValueOrDefault(WorldTextCategory.Sign));
        Assert.Equal(0, result.Counts.GetValueOrDefault(WorldTextCategory.CommandBlock));
    }

    [Fact]
    public async Task Translate_生成副本_原文不变_命令关键字保留()
    {
        CreateWorld();
        var originalRegion = Path.Combine(WorldPath, "region", "r.0.0.mca");
        var before = File.ReadAllBytes(originalRegion);

        var options = new WorldTextOptions
        {
            TargetLanguage = "zh-Hans",
            CopyWorld = true,
            OutputSuffix = "zh-Hans"
        };
        var report = await WorldTextScanner.TranslateAsync(WorldPath, options, TranslatorFactory.Create("zh-Hans"));

        Assert.NotNull(report.OutputWorld);
        Assert.True(Directory.Exists(report.OutputWorld));
        Assert.True(report.Translated >= 4, $"实际翻译 {report.Translated} 条");
        Assert.Equal(before, File.ReadAllBytes(originalRegion));

        using var region = RegionFile.Open(Path.Combine(report.OutputWorld!, "region", "r.0.0.mca"));
        var chunk = region.ReadChunk(0, 0);
        Assert.NotNull(chunk);

        var blockEntities = (NbtList)chunk!.Get("block_entities")!;
        var sign = (NbtCompound)blockEntities.Items[0];
        var messages = (NbtList)((NbtCompound)sign.Get("front_text")!).Get("messages")!;
        Assert.Contains("欢迎来到服务器", ((NbtString)messages.Items[0]).Value);
        Assert.Equal("{\"text\":\"Hello\"}", ((NbtString)messages.Items[1]).Value);

        var commandBlock = (NbtCompound)blockEntities.Items[1];
        Assert.Equal("say 欢迎", commandBlock.GetString("Command"));

        var entities = (NbtList)chunk.Get("entities")!;
        var item = (NbtCompound)((NbtCompound)entities.Items[0]).Get("Item")!;
        var tag = (NbtCompound)item.Get("tag")!;
        Assert.Contains("第一页内容", ((NbtString)((NbtList)tag.Get("pages")!).Items[0]).Value);
        Assert.Contains("神奇的书", ((NbtString)((NbtCompound)tag.Get("display")!).Get("Name")!).Value);
    }

    private void CreateWorld(string signJson = "{\"text\":\"歡迎來到伺服器\"}", string command = "say 歡迎")
    {
        var regionDirectory = Path.Combine(WorldPath, "region");
        Directory.CreateDirectory(regionDirectory);

        var level = new NbtCompound();
        var data = new NbtCompound();
        data.Set("LevelName", new NbtString("世界"));
        level.Set("Data", data);
        NbtIO.WriteFile(Path.Combine(WorldPath, "level.dat"), level, gzip: true);

        var regionPath = Path.Combine(regionDirectory, "r.0.0.mca");
        File.WriteAllBytes(regionPath, new byte[8192]);
        using var region = RegionFile.Open(regionPath);
        region.SetChunk(0, 0, BuildChunk(signJson, command));
        region.Save();
    }

    private static NbtCompound BuildChunk(string signJson = "{\"text\":\"歡迎來到伺服器\"}", string command = "say 歡迎")
    {
        var root = new NbtCompound();
        root.Set("DataVersion", new NbtInt(3953));

        var blockEntities = new NbtList(NbtIO.TagCompound);

        var sign = new NbtCompound();
        sign.Set("id", new NbtString("minecraft:oak_sign"));
        var front = new NbtCompound();
        var messages = new NbtList(NbtIO.TagString);
        messages.Items.Add(new NbtString(signJson));
        messages.Items.Add(new NbtString("{\"text\":\"Hello\"}"));
        front.Set("messages", messages);
        sign.Set("front_text", front);
        blockEntities.Items.Add(sign);

        var commandBlock = new NbtCompound();
        commandBlock.Set("id", new NbtString("minecraft:command_block"));
        commandBlock.Set("Command", new NbtString(command));
        blockEntities.Items.Add(commandBlock);

        root.Set("block_entities", blockEntities);

        var entities = new NbtList(NbtIO.TagCompound);
        var itemEntity = new NbtCompound();
        itemEntity.Set("id", new NbtString("minecraft:item"));
        var item = new NbtCompound();
        item.Set("id", new NbtString("minecraft:written_book"));
        item.Set("count", new NbtByte(1));
        var tag = new NbtCompound();
        var pages = new NbtList(NbtIO.TagString);
        pages.Items.Add(new NbtString("{\"text\":\"第一頁內容\"}"));
        tag.Set("pages", pages);
        var display = new NbtCompound();
        display.Set("Name", new NbtString("{\"text\":\"神奇的書\"}"));
        tag.Set("display", display);
        item.Set("tag", tag);
        itemEntity.Set("Item", item);
        entities.Items.Add(itemEntity);
        root.Set("entities", entities);

        return root;
    }

    [Fact]
    public async Task Translate_原文已是简体时_计入无需翻译而不是失败()
    {
        CreateWorld("{\"text\":\"欢迎来到服务器\"}", "say 欢迎");

        var options = new WorldTextOptions { TargetLanguage = "zh-Hans", CopyWorld = false };
        var report = await WorldTextScanner.TranslateAsync(WorldPath, options, TranslatorFactory.Create("zh-Hans"));

        Assert.Equal(0, report.Failed);
        Assert.True(report.Unchanged >= 2, $"无需翻译只有 {report.Unchanged} 条");
    }

    [Fact]
    public async Task Translate_原文含繁体时_正常转换()
    {
        CreateWorld("{\"text\":\"歡迎來到伺服器\"}", "say 歡迎");

        var options = new WorldTextOptions { TargetLanguage = "zh-Hans", CopyWorld = false };
        var report = await WorldTextScanner.TranslateAsync(WorldPath, options, TranslatorFactory.Create("zh-Hans"));

        Assert.Equal(0, report.Failed);
        Assert.True(report.Translated >= 2, $"实际翻译 {report.Translated} 条");
    }
}

public class WorldTextCoverageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pcl-worldcover-" + Guid.NewGuid().ToString("n"));

    public WorldTextCoverageTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (Exception) { /* 忽略清理失败 */ }
    }

    private string WorldPath => Path.Combine(_root, "世界");

    private const string FunctionText =
        "execute if score 玩家 目標 matches 1 run function 中文:函數\n" +
        "#指令擴充\n" +
        "tellraw @a [\"\",{\"text\":\" Youtuber須知 \",\"color\":\"red\"},{\"text\":\"<這裡>\",\"clickEvent\":{\"action\":\"run_command\",\"value\":\"/function tl:lobby/reset\"}}]\n" +
        "say 你說什麼\n";

    private sealed class BracketTranslator : ITextTranslator
    {
        public string Id => "en";

        public Task<string?> TranslateAsync(string text, CancellationToken cancellationToken = default)
            => Task.FromResult<string?>($"[{text}]");
    }

    [Fact]
    public void Scan_覆盖数据包_命令存储_成书标题_界面文字与结构()
    {
        CreateRichWorld();
        var result = WorldTextScanner.Scan(WorldPath, new WorldTextOptions());

        Assert.Equal(1, result.Counts.GetValueOrDefault(WorldTextCategory.Sign));           // 结构里的告示牌
        Assert.Equal(2, result.Counts.GetValueOrDefault(WorldTextCategory.Book));           // pages + title
        Assert.Equal(2, result.Counts.GetValueOrDefault(WorldTextCategory.CommandBlock));   // Command + LastOutput
        Assert.Equal(2, result.Counts.GetValueOrDefault(WorldTextCategory.Item));           // Name + Lore
        Assert.Equal(2, result.Counts.GetValueOrDefault(WorldTextCategory.LevelText));      // 存档名 + Boss 栏
        Assert.Equal(2, result.Counts.GetValueOrDefault(WorldTextCategory.DataPack));       // mcfunction + pack.mcmeta
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public async Task Translate_覆盖新增来源_不误改命令标识符()
    {
        CreateRichWorld();
        var options = new WorldTextOptions { TargetLanguage = "zh-Hans", CopyWorld = true, OutputSuffix = "简体" };
        var report = await WorldTextScanner.TranslateAsync(WorldPath, options, TranslatorFactory.Create("zh-Hans"));

        Assert.Equal(0, report.Failed);
        Assert.NotNull(report.OutputWorld);
        var output = report.OutputWorld!;

        var function = File.ReadAllText(Path.Combine(output, "datapacks", "FO", "data", "tl", "functions", "youtuber.mcfunction"));
        Assert.Contains("\"text\":\" Youtuber须知 \"", function);
        Assert.Contains("\"<这里>\"", function);
        Assert.Contains("/function tl:lobby/reset", function);
        Assert.Contains("execute if score 玩家 目標 matches 1 run function 中文:函數", function);
        // 「指令」是词组表里的繁简用语差异（指令 → 命令），后面再接单字转换
        Assert.Contains("#命令扩充", function);
        Assert.Contains("say 你说什么", function);

        var meta = File.ReadAllText(Path.Combine(output, "datapacks", "FO", "pack.mcmeta"));
        Assert.Contains("这是命钟其梦的命令包。", meta);

        var script = File.ReadAllText(Path.Combine(output, "datapacks", "FO", "data", "tl", "functions", "export.py"));
        Assert.Equal("# 匯出腳本 不應被改\n", script);

        var storage = NbtIO.ReadFile(Path.Combine(output, "data", "command_storage_minecraft.dat"), gzip: true);
        var contents = (NbtCompound)((NbtCompound)storage.Get("data")!).Get("contents")!;
        var lighter = (NbtList)((NbtCompound)contents.Get("pz")!).Get("lighter")!;
        var display = (NbtCompound)((NbtCompound)((NbtCompound)lighter.Items[0]).Get("tag")!).Get("display")!;
        Assert.Contains("点火器", display.GetString("Name"));
        Assert.Contains("点燃所有蜡烛", ((NbtString)((NbtList)display.Get("Lore")!).Items[0]).Value);

        var level = NbtIO.ReadFile(Path.Combine(output, "level.dat"), gzip: true);
        var data = (NbtCompound)level.Get("Data")!;
        Assert.Equal("【命钟其梦】", data.GetString("LevelName"));
        var boss = (NbtCompound)((NbtCompound)data.Get("CustomBossEvents")!).Get("minecraft:fragments")!;
        Assert.Contains("记忆碎片", boss.GetString("Name"));
        var enabled = (NbtList)((NbtCompound)data.Get("DataPacks")!).Get("Enabled")!;
        Assert.Equal("file/對話", ((NbtString)enabled.Items[0]).Value);

        var player = (NbtCompound)data.Get("Player")!;
        var bookTag = (NbtCompound)((NbtCompound)((NbtList)player.Get("Inventory")!).Items[0]).Get("tag")!;
        Assert.Equal("回忆录器—使用说明书", bookTag.GetString("title"));
        Assert.Contains("第一页内容", ((NbtString)((NbtList)bookTag.Get("pages")!).Items[0]).Value);

        using (var region = RegionFile.Open(Path.Combine(output, "region", "r.0.0.mca")))
        {
            var chunk = region.ReadChunk(0, 0)!;
            var commandBlock = (NbtCompound)((NbtList)chunk.Get("block_entities")!).Items[0];
            Assert.Contains("铃兰 与 凋零玫瑰", commandBlock.GetString("Command"));
            Assert.Contains("\"text\":\"木桶的钥匙\"", commandBlock.GetString("LastOutput"));
        }

        var structure = NbtIO.ReadFile(Path.Combine(output, "generated", "minecraft", "structures", "test.nbt"), gzip: true);
        var signText = "";
        foreach (var compound in structure.Descendants())
            if (compound.GetString("id") == "minecraft:sign")
                signText = compound.GetString("Text1") ?? "";
        Assert.Equal("{\"text\":\"楼梯\"}", signText);
    }

    [Fact]
    public async Task Translate_在线语言_跳过命令类文本_其余照常翻译()
    {
        CreateRichWorld();
        var options = new WorldTextOptions { TargetLanguage = "en", CopyWorld = false };
        var report = await WorldTextScanner.TranslateAsync(WorldPath, options, new BracketTranslator());

        Assert.True(report.Skipped >= 2, $"跳过 {report.Skipped} 条");
        Assert.Equal(0, report.Failed);

        var function = File.ReadAllText(Path.Combine(WorldPath, "datapacks", "FO", "data", "tl", "functions", "youtuber.mcfunction"));
        Assert.Equal(FunctionText, function);

        var meta = File.ReadAllText(Path.Combine(WorldPath, "datapacks", "FO", "pack.mcmeta"));
        Assert.Contains("[這是命鐘其夢的指令包]。", meta);

        using (var region = RegionFile.Open(Path.Combine(WorldPath, "region", "r.0.0.mca")))
        {
            var chunk = region.ReadChunk(0, 0)!;
            var commandBlock = (NbtCompound)((NbtList)chunk.Get("block_entities")!).Items[0];
            Assert.Equal("give @p spruce_sign{BlockEntityTag:{Text1:'{\"text\":\"鈴蘭 與 凋零玫瑰\"}'}}", commandBlock.GetString("Command"));
            Assert.Contains("[木桶的鑰匙]", commandBlock.GetString("LastOutput"));
        }
    }

    [Fact]
    public async Task Translate_转义Unicode书页_成书与数据包命令都能转换()
    {
        var data = new NbtCompound();
        data.Set("LevelName", new NbtString("世界"));
        var player = new NbtCompound();
        var inventory = new NbtList(NbtIO.TagCompound);
        var book = new NbtCompound();
        book.Set("id", new NbtString("minecraft:written_book"));
        var bookTag = new NbtCompound();
        bookTag.Set("title", new NbtString("回憶錄器—使用說明書"));
        var pages = new NbtList(NbtIO.TagString);
        pages.Items.Add(new NbtString("""{"extra":[{"text":"\u56de\u61b6\u9304\u5668"},{"text":"\u4f7f\u7528\u8aaa\u660e\u66f8","color":"light_purple"}],"text":""}"""));
        bookTag.Set("pages", pages);
        book.Set("tag", bookTag);
        inventory.Items.Add(book);
        player.Set("Inventory", inventory);
        data.Set("Player", player);
        var level = new NbtCompound();
        level.Set("Data", data);
        Directory.CreateDirectory(WorldPath);
        NbtIO.WriteFile(Path.Combine(WorldPath, "level.dat"), level, gzip: true);

        var functions = Path.Combine(WorldPath, "datapacks", "FO", "data", "tl", "functions");
        Directory.CreateDirectory(functions);
        const string command = """item replace block 1992 1 1988 container.13 with written_book{pages:['["",{"text":"\\u56de\\u61b6\\u9304\\u5668\\n \\u0020"},{"text":"\\u8a18\\u61b6\\u788e\\u7247","color":"light_purple"}]'],title:"回憶錄器—使用說明書",author:""}""";
        File.WriteAllText(Path.Combine(functions, "reset.mcfunction"), command + "\n");

        var categories = WorldTextCategories.Books | WorldTextCategories.DataPacks;
        var scan = WorldTextScanner.Scan(WorldPath, new WorldTextOptions { Categories = categories });
        Assert.Equal(2, scan.Counts.GetValueOrDefault(WorldTextCategory.Book));
        Assert.Equal(1, scan.Counts.GetValueOrDefault(WorldTextCategory.DataPack));

        var report = await WorldTextScanner.TranslateAsync(
            WorldPath,
            new WorldTextOptions { TargetLanguage = "zh-Hans", CopyWorld = false, Categories = categories },
            TranslatorFactory.Create("zh-Hans"));
        Assert.Equal(0, report.Failed);
        Assert.Equal(3, report.Translated);

        var levelAfter = NbtIO.ReadFile(Path.Combine(WorldPath, "level.dat"), gzip: true);
        var dataAfter = (NbtCompound)levelAfter.Get("Data")!;
        var playerAfter = (NbtCompound)dataAfter.Get("Player")!;
        var bookAfter = (NbtCompound)((NbtList)playerAfter.Get("Inventory")!).Items[0];
        var tagAfter = (NbtCompound)bookAfter.Get("tag")!;
        Assert.Equal("回忆录器—使用说明书", tagAfter.GetString("title"));
        var pageAfter = ((NbtString)((NbtList)tagAfter.Get("pages")!).Items[0]).Value;
        Assert.Contains("回忆录器", pageAfter);
        Assert.Contains("使用说明书", pageAfter);

        var function = File.ReadAllText(Path.Combine(functions, "reset.mcfunction"));
        Assert.Contains("""\\u56de\\u5fc6\\u5f55\\u5668""", function);
        Assert.Contains("""\\u8bb0\\u5fc6\\u788e\\u7247""", function);
        Assert.Contains("""\\u0020""", function);
        Assert.Contains("title:\"回忆录器—使用说明书\"", function);
    }

    private void CreateRichWorld()
    {
        // level.dat：存档名、Boss 栏、数据包引用、单人玩家背包里的成书
        var data = new NbtCompound();
        data.Set("LevelName", new NbtString("【命鐘其夢】"));
        var boss = new NbtCompound();
        boss.Set("Name", new NbtString("{\"extra\":[{\"text\":\"蒐集了 100 個記憶碎片\"}],\"text\":\"\"}"));
        var events = new NbtCompound();
        events.Set("minecraft:fragments", boss);
        data.Set("CustomBossEvents", events);
        var packs = new NbtCompound();
        var enabled = new NbtList(NbtIO.TagString);
        enabled.Items.Add(new NbtString("file/對話"));
        packs.Set("Enabled", enabled);
        data.Set("DataPacks", packs);
        var player = new NbtCompound();
        var inventory = new NbtList(NbtIO.TagCompound);
        var book = new NbtCompound();
        book.Set("id", new NbtString("minecraft:written_book"));
        var bookTag = new NbtCompound();
        bookTag.Set("title", new NbtString("回憶錄器—使用說明書"));
        var pages = new NbtList(NbtIO.TagString);
        pages.Items.Add(new NbtString("{\"text\":\"第一頁內容\"}"));
        bookTag.Set("pages", pages);
        book.Set("tag", bookTag);
        inventory.Items.Add(book);
        player.Set("Inventory", inventory);
        data.Set("Player", player);
        var level = new NbtCompound();
        level.Set("Data", data);
        Directory.CreateDirectory(WorldPath);
        NbtIO.WriteFile(Path.Combine(WorldPath, "level.dat"), level, gzip: true);

        // 区块里的命令方块：Command（命令类文本）与 LastOutput（展示文本）
        var regionDirectory = Path.Combine(WorldPath, "region");
        Directory.CreateDirectory(regionDirectory);
        var regionPath = Path.Combine(regionDirectory, "r.0.0.mca");
        File.WriteAllBytes(regionPath, new byte[8192]);
        using (var region = RegionFile.Open(regionPath))
        {
            var chunk = new NbtCompound();
            chunk.Set("DataVersion", new NbtInt(2975));
            var blockEntities = new NbtList(NbtIO.TagCompound);
            var commandBlock = new NbtCompound();
            commandBlock.Set("id", new NbtString("minecraft:command_block"));
            commandBlock.Set("Command", new NbtString("give @p spruce_sign{BlockEntityTag:{Text1:'{\"text\":\"鈴蘭 與 凋零玫瑰\"}'}}"));
            commandBlock.Set("LastOutput", new NbtString("{\"extra\":[{\"text\":\"木桶的鑰匙\"}],\"text\":\"\"}"));
            blockEntities.Items.Add(commandBlock);
            chunk.Set("block_entities", blockEntities);
            region.SetChunk(0, 0, chunk);
            region.Save();
        }

        // 命令存储
        var dataDirectory = Path.Combine(WorldPath, "data");
        Directory.CreateDirectory(dataDirectory);
        var storage = new NbtCompound();
        var storageData = new NbtCompound();
        var contents = new NbtCompound();
        var pz = new NbtCompound();
        var lighter = new NbtList(NbtIO.TagCompound);
        var item = new NbtCompound();
        item.Set("id", new NbtString("minecraft:paper"));
        var itemTag = new NbtCompound();
        var display = new NbtCompound();
        display.Set("Name", new NbtString("{\"text\":\"點火器\"}"));
        var lore = new NbtList(NbtIO.TagString);
        lore.Items.Add(new NbtString("{\"text\":\"點燃所有蠟燭\"}"));
        display.Set("Lore", lore);
        itemTag.Set("display", display);
        item.Set("tag", itemTag);
        lighter.Items.Add(item);
        pz.Set("lighter", lighter);
        contents.Set("pz", pz);
        storageData.Set("contents", contents);
        storage.Set("data", storageData);
        storage.Set("DataVersion", new NbtInt(2975));
        NbtIO.WriteFile(Path.Combine(dataDirectory, "command_storage_minecraft.dat"), storage, gzip: true);

        // 结构文件里的告示牌
        var structureDirectory = Path.Combine(WorldPath, "generated", "minecraft", "structures");
        Directory.CreateDirectory(structureDirectory);
        var structure = new NbtCompound();
        var blocks = new NbtList(NbtIO.TagCompound);
        var block = new NbtCompound();
        var blockNbt = new NbtCompound();
        blockNbt.Set("id", new NbtString("minecraft:sign"));
        blockNbt.Set("Text1", new NbtString("{\"text\":\"樓梯\"}"));
        block.Set("nbt", blockNbt);
        blocks.Items.Add(block);
        structure.Set("blocks", blocks);
        NbtIO.WriteFile(Path.Combine(structureDirectory, "test.nbt"), structure, gzip: true);

        // 数据包：函数、python 脚本（不应处理）、pack.mcmeta
        var functionsDirectory = Path.Combine(WorldPath, "datapacks", "FO", "data", "tl", "functions");
        Directory.CreateDirectory(functionsDirectory);
        File.WriteAllText(Path.Combine(functionsDirectory, "youtuber.mcfunction"), FunctionText);
        File.WriteAllText(Path.Combine(functionsDirectory, "export.py"), "# 匯出腳本 不應被改\n");
        File.WriteAllText(Path.Combine(WorldPath, "datapacks", "FO", "pack.mcmeta"),
            "{\"pack\":{\"pack_format\":8,\"description\":\"這是命鐘其夢的指令包。\"}}");
    }
}

public class RegionFileEmptyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pcl-emptyregion-" + Guid.NewGuid().ToString("n"));

    public RegionFileEmptyTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (Exception) { /* 忽略清理失败 */ }
    }

    [Fact]
    public void Open_零字节区域文件_视为没有区块而不抛异常()
    {
        var path = Path.Combine(_root, "r.0.0.mca");
        File.WriteAllBytes(path, Array.Empty<byte>());

        using var region = RegionFile.Open(path);

        Assert.Empty(region.EnumerateChunks());
    }

    [Fact]
    public void Scan_只有空区域文件时_不产生区域文件过短警告()
    {
        var world = Path.Combine(_root, "空区域世界");
        var entities = Path.Combine(world, "entities");
        Directory.CreateDirectory(entities);
        var data = new NbtCompound();
        data.Set("LevelName", new NbtString("空区域世界"));
        var root = new NbtCompound();
        root.Set("Data", data);
        NbtIO.WriteFile(Path.Combine(world, "level.dat"), root, gzip: true);
        File.WriteAllBytes(Path.Combine(entities, "r.0.0.mca"), Array.Empty<byte>());

        var result = WorldTextScanner.Scan(world, new WorldTextOptions { Categories = WorldTextCategories.All & ~WorldTextCategories.LevelTexts });

        Assert.Equal(0, result.Total);
        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("区域文件过短"));
    }
}

public class WorldCatalogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pcl-worldinfo-" + Guid.NewGuid().ToString("n"));

    public WorldCatalogTests() => Directory.CreateDirectory(Path.Combine(_root, "saves"));

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch (Exception) { /* 忽略清理失败 */ }
    }

    private string SavesPath => Path.Combine(_root, "saves");

    [Fact]
    public void List_读取名称版本时间_并按最后游玩倒序()
    {
        CreateLevel(Path.Combine(SavesPath, "旧世界"), "旧世界", "1.16.5", 1_600_000_000_000L);
        CreateLevel(Path.Combine(SavesPath, "新世界"), "新世界", "1.20.1", 1_700_000_000_000L);

        var list = WorldCatalog.List(SavesPath);

        Assert.Equal(2, list.Count);
        Assert.Equal("新世界", list[0].LevelName);
        Assert.Equal("1.20.1", list[0].VersionName);
        Assert.True(list[0].IsValid);
        Assert.Equal("旧世界", list[1].LevelName);
    }

    [Fact]
    public void Read_缺少level_dat时标记无效并回退文件夹名()
    {
        var directory = Path.Combine(SavesPath, "损坏存档");
        Directory.CreateDirectory(directory);

        var summary = WorldCatalog.Read(directory);

        Assert.False(summary.IsValid);
        Assert.Equal("损坏存档", summary.DisplayName);
        Assert.Contains("level.dat", summary.Error);
    }

    [Fact]
    public void Read_解码内嵌图标()
    {
        var directory = Path.Combine(SavesPath, "带图标");
        var icon = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        CreateLevel(directory, "带图标", "1.20.1", 1_700_000_000_000L, Convert.ToBase64String(icon));

        var summary = WorldCatalog.Read(directory);

        Assert.True(summary.IsValid);
        Assert.Equal(icon, summary.IconPng);
        Assert.NotNull(summary.LastPlayedLocal);
    }

    private static void CreateLevel(string directory, string name, string version, long lastPlayed, string? icon = null)
    {
        Directory.CreateDirectory(directory);
        var data = new NbtCompound();
        data.Set("LevelName", new NbtString(name));
        data.Set("DataVersion", new NbtInt(3953));
        data.Set("LastPlayed", new NbtLong(lastPlayed));
        var versionTag = new NbtCompound();
        versionTag.Set("Name", new NbtString(version));
        data.Set("Version", versionTag);
        if (icon is not null)
            data.Set("Icon", new NbtString(icon));
        var root = new NbtCompound();
        root.Set("Data", data);
        NbtIO.WriteFile(Path.Combine(directory, "level.dat"), root, gzip: true);
        File.WriteAllBytes(Path.Combine(directory, "dummy.dat"), new byte[16]);
    }
}
