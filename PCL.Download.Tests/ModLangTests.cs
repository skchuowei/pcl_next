using System.IO.Compression;
using System.Text;

namespace PCL.Download.Tests;

/// <summary>
/// Mod 汉化内核回归：jar 扫描、JSON/legacy 读写、占位符保护、写回备份、文言转换。
/// </summary>
public class ModLangTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "pcl-modlang-tests", Guid.NewGuid().ToString("N"));

    private string TempPath(string name)
    {
        string path = Path.Combine(_root, name);
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        return path;
    }

    private static void CreateJar(string path, params (string Name, string Content)[] entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = zip.CreateEntry(name);
            using var stream = entry.Open();
            byte[] bytes = new UTF8Encoding(false).GetBytes(content);
            stream.Write(bytes, 0, bytes.Length);
        }
    }

    private static Dictionary<string, string> ReadEntry(string jarPath, string entryPath)
    {
        using var zip = ZipFile.OpenRead(jarPath);
        var entry = zip.Entries.Single(e => e.FullName == entryPath);
        using var stream = entry.Open();
        return ModLangDocument.ReadJson(stream);
    }

    [Fact]
    public void ScanJar_识别普通嵌套文言与已有中文()
    {
        string jar = TempPath("mods/alpha.jar");
        CreateJar(jar,
            ("assets/alpha/lang/en_us.json", "{\"a\":\"Hello\",\"b\":\"%s damage\"}"),
            ("assets/alpha/lang/zh_cn.json", "{\"a\":\"你好\"}"),
            ("assets/tacz/custom/pack/assets/tacz/lang/en_us.json", "{\"c\":\"Gun\"}"),
            ("assets/alpha/lang/lzh.json", "{\"a\":\"汝安\"}"));

        var mod = ModLangScanner.ScanJar(jar);

        Assert.NotNull(mod);
        Assert.Equal(2, mod!.Sources.Count);
        Assert.True(mod.HasZhCn);
        Assert.True(mod.HasLzh);
        Assert.Equal(1, mod.LzhKeyCount);
        Assert.True(mod.Sources.Single(s => s.EntryPath == "assets/alpha/lang/en_us.json").TargetExists);
        var nested = mod.Sources.Single(s => s.EntryPath == "assets/tacz/custom/pack/assets/tacz/lang/en_us.json");
        Assert.False(nested.TargetExists);
        Assert.Equal(1, nested.KeyCount);
    }

    [Fact]
    public void ScanJar_识别旧版lang并给出zh_CN目标()
    {
        string jar = TempPath("mods/old.jar");
        CreateJar(jar, ("assets/old/lang/en_US.lang", "item.foo=Hello\n#comment\nitem.bar=World\n"));

        var mod = ModLangScanner.ScanJar(jar);

        Assert.NotNull(mod);
        var source = Assert.Single(mod!.Sources);
        Assert.Equal(ModLangKind.LegacyLang, source.Kind);
        Assert.Equal("assets/old/lang/zh_CN.lang", source.TargetEntryPath);
        Assert.Equal(2, source.KeyCount);
    }

    [Fact]
    public void ScanFolder_默认跳过disabled()
    {
        CreateJar(TempPath("mods/a.jar"), ("assets/a/lang/en_us.json", "{\"a\":\"A\"}"));
        CreateJar(TempPath("mods/b.jar.disabled"), ("assets/b/lang/en_us.json", "{\"b\":\"B\"}"));

        var list = ModLangScanner.ScanFolder(TempPath("mods"));

        Assert.Single(list);
        Assert.Equal("a.jar", list[0].FileName);
    }

    [Fact]
    public void ReadWrite_JSON保持中文不转义且可回读()
    {
        var source = new Dictionary<string, string>
        {
            ["first"] = "第一条",
            ["second"] = "第二 \"条\"\n换行",
        };

        string text = ModLangDocument.WriteJson(source);
        Assert.Contains("第一条", text);
        Assert.DoesNotContain("\\u7b2c", text);

        using var stream = new MemoryStream(new UTF8Encoding(false).GetBytes(text));
        var parsed = ModLangDocument.ReadJson(stream);
        Assert.Equal(source["first"], parsed["first"]);
        Assert.Equal(source["second"], parsed["second"]);
        Assert.Equal(["first", "second"], parsed.Keys.ToArray());
    }

    [Fact]
    public void ReadWrite_legacy保留等号后的空格()
    {
        using var stream = new MemoryStream(new UTF8Encoding(false).GetBytes("a= Hello\n#x\nb=World\n"));
        var parsed = ModLangDocument.ReadLegacy(stream);
        Assert.Equal(" Hello", parsed["a"]);
        Assert.Equal("World", parsed["b"]);
        Assert.Equal("a= Hello\nb=World\n", ModLangDocument.WriteLegacy(parsed));
    }

    [Theory]
    [InlineData("Hello", true)]
    [InlineData("Right-click to open", true)]
    [InlineData("你好", false)]
    [InlineData("%s", false)]
    [InlineData("12345", false)]
    [InlineData("§aHello", false)]
    [InlineData("item.foo.bar", false)]
    [InlineData("", false)]
    public void ShouldTranslate_只挑选值得翻译的值(string value, bool expected)
    {
        Assert.Equal(expected, ModLangDocument.ShouldTranslate(value));
    }

    [Theory]
    [InlineData("%s deals %d damage", "%s 造成 %d 点伤害", true)]
    [InlineData("%s deals %d damage", "%s 造成伤害", false)]
    [InlineData("%1$s and %2$s", "%2$s 与 %1$s", true)]
    [InlineData("%1$s", "%s", false)]
    [InlineData("No placeholder", "没有占位符", true)]
    public void PlaceholdersMatch_数量与类型一致才通过(string source, string translated, bool expected)
    {
        Assert.Equal(expected, ModLangDocument.PlaceholdersMatch(source, translated));
    }

    [Fact]
    public void Apply_写回生成备份且不丢原有条目()
    {
        string jar = TempPath("mods/alpha.jar");
        CreateJar(jar,
            ("assets/alpha/lang/en_us.json", "{\"a\":\"Hello\"}"),
            ("assets/alpha/textures/x.txt", "keep-me"));

        byte[] original = File.ReadAllBytes(jar);
        var applier = new ModLangApplier(TempPath("backup"));
        var patch = new ModLangPatch
        {
            SourceEntryPath = "assets/alpha/lang/en_us.json",
            TargetEntryPath = "assets/alpha/lang/zh_cn.json",
            Entries = new Dictionary<string, string> { ["a"] = "你好" },
        };

        var result = applier.Apply(jar, [patch], "mods/alpha.jar");

        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, result.WrittenFiles);
        Assert.NotNull(result.BackupPath);
        Assert.True(File.Exists(result.BackupPath));
        Assert.Equal(original, File.ReadAllBytes(result.BackupPath!));

        var zh = ReadEntry(jar, "assets/alpha/lang/zh_cn.json");
        Assert.Equal("你好", zh["a"]);

        using var zip = ZipFile.OpenRead(jar);
        Assert.Contains(zip.Entries, e => e.FullName == "assets/alpha/textures/x.txt");
        Assert.Contains(zip.Entries, e => e.FullName == "assets/alpha/lang/en_us.json");
    }

    [Fact]
    public void Apply_覆盖已有zh_cn时不产生重复条目()
    {
        string jar = TempPath("mods/beta.jar");
        CreateJar(jar,
            ("assets/beta/lang/en_us.json", "{\"a\":\"Hello\"}"),
            ("assets/beta/lang/zh_cn.json", "{\"a\":\"旧值\"}"));

        var applier = new ModLangApplier(TempPath("backup"));
        var patch = new ModLangPatch
        {
            TargetEntryPath = "assets/beta/lang/zh_cn.json",
            Entries = new Dictionary<string, string> { ["a"] = "新值" },
        };

        var result = applier.Apply(jar, [patch]);

        Assert.True(result.Ok, result.Error);
        using var zip = ZipFile.OpenRead(jar);
        Assert.Single(zip.Entries, e => e.FullName == "assets/beta/lang/zh_cn.json");
        Assert.Equal("新值", ReadEntry(jar, "assets/beta/lang/zh_cn.json")["a"]);
    }

    [Fact]
    public void Apply_重复目标路径只写一次()
    {
        string jar = TempPath("mods/gamma.jar");
        CreateJar(jar, ("assets/gamma/lang/en_us.json", "{\"a\":\"Hello\"}"));

        var applier = new ModLangApplier(TempPath("backup"));
        var patch1 = new ModLangPatch
        {
            TargetEntryPath = "assets/gamma/lang/zh_cn.json",
            Entries = new Dictionary<string, string> { ["a"] = "一" },
        };
        var patch2 = new ModLangPatch
        {
            TargetEntryPath = "assets/gamma/lang/zh_cn.json",
            Entries = new Dictionary<string, string> { ["a"] = "二" },
        };

        var result = applier.Apply(jar, [patch1, patch2]);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, result.WrittenFiles);
        Assert.Equal("二", ReadEntry(jar, "assets/gamma/lang/zh_cn.json")["a"]);
    }

    [Fact]
    public void Wenyan_读取lzh并转换为简体补丁()
    {
        string jar = TempPath("mods/wenyan.jar");
        CreateJar(jar, ("assets/w/lang/lzh.json", "{\"a\":\"汝安，世界\",\"b\":\"\"}"));

        var patch = ModLangWenyan.BuildPatch(jar, "assets/w/lang/lzh.json",
            text => text.Replace('汝', '你'));

        Assert.Equal("assets/w/lang/zh_cn.json", patch.TargetEntryPath);
        Assert.Equal("你安，世界", patch.Entries["a"]);
        Assert.Equal("", patch.Entries["b"]);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch
        {
            // 临时目录清理失败不影响测试结论
        }
    }
}
