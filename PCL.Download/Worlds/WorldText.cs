using System.Collections.Generic;

namespace PCL.Download.Worlds;

/// <summary>存档里可翻译文本的类别。</summary>
public enum WorldTextCategory
{
    Sign,
    CommandBlock,
    Book,
    Item,
    Entity,
    Scoreboard,
    /// <summary>数据包里的函数（.mcfunction）与文本文件（.json / .mcmeta / .txt）。</summary>
    DataPack,
    /// <summary>存档界面文字：存档名（LevelName）与 Boss 栏名称。</summary>
    LevelText
}

[Flags]
public enum WorldTextCategories
{
    None = 0,
    Signs = 1 << 0,
    CommandBlocks = 1 << 1,
    Books = 1 << 2,
    Items = 1 << 3,
    Entities = 1 << 4,
    Scoreboards = 1 << 5,
    DataPacks = 1 << 6,
    LevelTexts = 1 << 7,
    All = Signs | CommandBlocks | Books | Items | Entities | Scoreboards | DataPacks | LevelTexts
}

public sealed class WorldTextOptions
{
    /// <summary>要处理的类别；默认全开。</summary>
    public WorldTextCategories Categories { get; set; } = WorldTextCategories.All;

    /// <summary>目标语言，如 <c>zh-Hant</c> / <c>zh-Hans</c> / <c>en</c> / <c>ja</c>。</summary>
    public string TargetLanguage { get; set; } = "zh-Hant";

    /// <summary>源语言，目前只允许中文，默认 <c>zh-CN</c>。</summary>
    public string SourceLanguage { get; set; } = "zh-CN";

    /// <summary>true 时复制出一份新存档再改；false 时原地修改（调用方必须先备份）。</summary>
    public bool CopyWorld { get; set; } = true;

    /// <summary>副本目录名后缀，默认取目标语言。</summary>
    public string? OutputSuffix { get; set; }

    public bool Has(WorldTextCategories category) => (Categories & category) != 0;
}

/// <summary>一条待翻译文本（扫描阶段用于预览，执行阶段用于回写）。</summary>
public sealed class WorldTextItem
{
    public WorldTextCategory Category { get; init; }
    public string SourceFile { get; init; } = "";
    public int ChunkX { get; init; } = -1;
    public int ChunkZ { get; init; } = -1;
    public string Original { get; set; } = "";
    public string Translation { get; set; } = "";

    public string Location => ChunkX >= 0 ? $"{SourceFile} ({ChunkX}, {ChunkZ})" : SourceFile;
}

public sealed class WorldScanResult
{
    public Dictionary<WorldTextCategory, int> Counts { get; } = [];
    public List<WorldTextItem> Samples { get; } = [];
    public List<string> Warnings { get; } = [];
    public int Total => Counts.Values.Sum();
}

public sealed class WorldTranslationReport
{
    public int Total { get; set; }
    public int Translated { get; set; }
    public int Unchanged { get; set; }
    public int Failed { get; set; }
    /// <summary>因目标语言不支持而跳过的条目（命令类文本只支持简繁离线互转）。</summary>
    public int Skipped { get; set; }
    public string? OutputWorld { get; set; }
    public List<string> Failures { get; } = [];
    public List<WorldTextItem> Samples { get; } = [];
    public List<string> Warnings { get; } = [];
}
