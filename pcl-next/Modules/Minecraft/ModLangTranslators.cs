using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using MeloongCore;
using Newtonsoft.Json.Linq;

#nullable enable

namespace PCL;

/// <summary>汉化使用的机器翻译通道。</summary>
public enum ModLangProvider
{
    /// <summary>Bing 网页通道优先，失败自动降级 MyMemory。</summary>
    Auto,

    /// <summary>仅 Bing 网页通道。</summary>
    Bing,

    /// <summary>仅 MyMemory 免费接口（额度小，速度慢）。</summary>
    MyMemory,
}

/// <summary>
/// 一次翻译请求的提供方。实现需保证返回数组与输入一一对应；数量对不上时抛异常，由链式降级处理。
/// </summary>
internal interface IModLangTranslator
{
    string Name { get; }
    int MaxBatchChars { get; }
    int MaxBatchItems { get; }
    string[] Translate(IReadOnlyList<string> texts, CancellationToken cancellationToken);
}

/// <summary>
/// Bing 网页翻译通道。非官方接口：token 从翻译页取，8 分钟后或失败时刷新。
/// </summary>
internal sealed class BingTranslator : IModLangTranslator
{
    private const string Separator = "\u241E";
    private readonly object _tokenLock = new();
    private string _token = "";
    private string _key = "";
    private DateTime _tokenTime = DateTime.MinValue;
    private DateTime _lastRequest = DateTime.MinValue;

    public string Name => "Bing";
    public int MaxBatchChars => 900;
    public int MaxBatchItems => 12;

    public string[] Translate(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        if (texts.Count == 0) return Array.Empty<string>();

        EnsureToken(false);
        string joined = string.Join("\n" + Separator + "\n", texts);
        try
        {
            return Request(joined, texts.Count, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            EnsureToken(true);
            return Request(joined, texts.Count, cancellationToken);
        }
    }

    private string[] Request(string joined, int expected, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Throttle();

        string ig = Guid.NewGuid().ToString();
        string body = "fromLang=en&to=zh-Hans&text=" + Uri.EscapeDataString(joined)
                      + "&token=" + Uri.EscapeDataString(_token)
                      + "&key=" + Uri.EscapeDataString(_key);
        string json;
        try
        {
            json = ModNet.NetRequestByClient(
                $"https://cn.bing.com/ttranslatev3?isVertical=1&IG={ig}&IID=translator.5028.1",
                HttpMethod.Post, body, "application/x-www-form-urlencoded",
                "application/json, text/plain, */*", 30000,
                new[,]
                {
                    { "Accept-Language", "zh-CN,zh;q=0.9,en;q=0.6" },
                    { "Origin", "https://cn.bing.com" },
                    { "Referer", "https://cn.bing.com/translator" },
                },
                RequireJson: true, SimulateBrowserHeaders: true, MakeLog: false);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Bing 翻译请求失败");
            throw;
        }

        JToken token = JToken.Parse(json);
        if (token is JArray array)
        {
            if (array.Count == 0) throw new FormatException("Bing 返回空数组");
            token = array[0];
        }

        var translations = token["translations"] as JArray;
        if (translations is null || translations.Count == 0)
        {
            throw new FormatException("Bing 返回结果缺少 translations");
        }

        string text = translations[0]?["text"]?.Value<string>() ?? "";
        if (string.IsNullOrWhiteSpace(text)) throw new FormatException("Bing 返回空译文");

        if (expected == 1) return [text.Trim('\r', '\n', ' ')];

        string[] parts = text.Split(Separator);
        if (parts.Length != expected)
        {
            // Bing 偶尔会把分隔符吞掉或改写，只留下换行。若逐行数量对得上就按行接收。
            var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => p.Length > 0)
                .ToArray();
            if (lines.Length != expected)
            {
                throw new FormatException($"Bing 批量译文数量不一致（期望 {expected}，实际 {parts.Length}）");
            }

            parts = lines;
        }

        return parts.Select(p => p.Trim('\r', '\n', ' ')).ToArray();
    }

    private void EnsureToken(bool force)
    {
        lock (_tokenLock)
        {
            if (!force && _token.Length > 0 && DateTime.Now - _tokenTime < TimeSpan.FromMinutes(8)) return;

            Exception? last = null;
            foreach (string host in new[] { "https://cn.bing.com", "https://www.bing.com" })
            {
                try
                {
                    string url = host + "/translator?cb=" + DateTime.Now.Ticks;
                    string html = ModNet.NetRequestByClient(
                        url, HttpMethod.Get, null, null, "text/html,application/xhtml+xml", 20000,
                        new[,]
                        {
                            { "Cache-Control", "no-cache" },
                            { "Accept-Language", "zh-CN,zh;q=0.9,en;q=0.6" },
                        },
                        SimulateBrowserHeaders: true, MakeLog: false);

                    var match = System.Text.RegularExpressions.Regex.Match(
                        html, "params_AbusePreventionHelper\\s*=\\s*\\[(\\d+),\"([^\"]+)\"");
                    if (!match.Success) throw new FormatException("翻译页缺少 params_AbusePreventionHelper");

                    _key = match.Groups[1].Value;
                    _token = match.Groups[2].Value;
                    _tokenTime = DateTime.Now;
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                }
            }

            Logger.Warn(last!, "获取 Bing 翻译 token 失败");
            throw new Exception("无法连接 Bing 翻译通道", last);
        }
    }

    private void Throttle()
    {
        TimeSpan wait = TimeSpan.FromMilliseconds(150) - (DateTime.Now - _lastRequest);
        if (wait > TimeSpan.Zero) Thread.Sleep(wait);
        _lastRequest = DateTime.Now;
    }
}

/// <summary>
/// MyMemory 免费接口。单次查询上限约 500 字节，匿名额度很小，仅作降级通道。
/// </summary>
internal sealed class MyMemoryTranslator : IModLangTranslator
{
    private const string Separator = "\u241E";
    public string Name => "MyMemory";
    public int MaxBatchChars => 350;
    public int MaxBatchItems => 8;

    public string[] Translate(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        if (texts.Count == 0) return Array.Empty<string>();
        cancellationToken.ThrowIfCancellationRequested();

        string joined = string.Join("\n" + Separator + "\n", texts);
        if (joined.Length > 480) throw new ArgumentException("MyMemory 单次请求过长，交给上一层拆分");

        string url = "https://api.mymemory.translated.net/get?q=" + Uri.EscapeDataString(joined)
                     + "&langpair=en|zh-CN";
        string json = ModNet.NetRequestByClient(
            url, HttpMethod.Get, null, null, "application/json", 25000,
            new[,] { { "Accept-Language", "zh-CN,zh;q=0.9" } },
            RequireJson: true, SimulateBrowserHeaders: true, MakeLog: false);

        var obj = JObject.Parse(json);
        if (Convert.ToBoolean(obj["quotaFinished"]?.ToString() ?? "false"))
        {
            throw new InvalidOperationException("MyMemory 今日免费额度已用完");
        }

        if (Convert.ToInt32(obj["responseStatus"]?.ToString() ?? "0") != 200)
        {
            throw new FormatException("MyMemory 返回状态异常：" + obj["responseStatus"]);
        }

        string text = WebUtility.HtmlDecode(obj["responseData"]?["translatedText"]?.Value<string>() ?? "");
        if (string.IsNullOrWhiteSpace(text) || text.Contains("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase))
        {
            throw new FormatException("MyMemory 返回空译文或额度提示");
        }

        if (texts.Count == 1) return [text.Trim('\r', '\n', ' ')];

        string[] parts = text.Split(Separator);
        if (parts.Length != texts.Count)
        {
            var lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries)
                .Select(p => p.Trim())
                .Where(p => p.Length > 0)
                .ToArray();
            if (lines.Length != texts.Count)
            {
                throw new FormatException($"MyMemory 批量译文数量不一致（期望 {texts.Count}，实际 {parts.Length}）");
            }

            parts = lines;
        }

        return parts.Select(p => p.Trim('\r', '\n', ' ')).ToArray();
    }
}

/// <summary>
/// 翻译通道链：按顺序尝试，失败自动降级；整批都失败时二分拆分，隔离问题条目。
/// </summary>
internal sealed class ModLangTranslatorChain
{
    private readonly List<IModLangTranslator> _providers;

    public ModLangTranslatorChain(ModLangProvider provider)
    {
        _providers = provider switch
        {
            ModLangProvider.Bing => [new BingTranslator()],
            ModLangProvider.MyMemory => [new MyMemoryTranslator()],
            _ => [new BingTranslator(), new MyMemoryTranslator()],
        };
    }

    public string ProviderName => string.Join(" → ", _providers.Select(p => p.Name));

    /// <summary>按首选通道的批量上限切分，降级到 MyMemory 时由二分逻辑兜底。</summary>
    public int MaxBatchChars => _providers[0].MaxBatchChars;

    /// <summary>单批最多条目数；过大时网页翻译容易丢失分隔符。</summary>
    public int MaxBatchItems => _providers[0].MaxBatchItems;

    public string[] Translate(IReadOnlyList<string> texts, CancellationToken cancellationToken)
    {
        if (texts.Count == 0) return Array.Empty<string>();

        Exception? last = null;
        foreach (var provider in _providers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return provider.Translate(texts, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
                Logger.Warn($"翻译通道 {provider.Name} 失败，尝试下一条：{ex.Message}");
            }
        }

        if (texts.Count > 1)
        {
            int mid = texts.Count / 2;
            string[] left = Translate(texts.Take(mid).ToList(), cancellationToken);
            string[] right = Translate(texts.Skip(mid).ToList(), cancellationToken);
            return left.Concat(right).ToArray();
        }

        throw new Exception("所有翻译通道均失败", last);
    }
}

/// <summary>
/// 跨 Mod 的翻译记忆：同一个英文串永远复用第一次得到的中文，保证术语统一。
/// </summary>
internal sealed class ModLangCache
{
    private readonly string _path;
    private readonly Dictionary<string, string> _entries = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private int _dirty;

    public ModLangCache(string path)
    {
        _path = path;
        Load();
    }

    public int Count
    {
        get
        {
            lock (_lock) return _entries.Count;
        }
    }

    public int Dirty
    {
        get
        {
            lock (_lock) return _dirty;
        }
    }

    public bool TryGet(string key, out string value)
    {
        lock (_lock) return _entries.TryGetValue(key, out value!);
    }

    public void Put(string key, string value)
    {
        if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(value)) return;
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var existing) && existing == value) return;
            _entries[key] = value;
            _dirty++;
        }
    }

    public void Save(bool force = false)
    {
        try
        {
            string? dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string json;
            lock (_lock)
            {
                if (_dirty == 0 && !force) return;
                json = new JObject
                {
                    ["version"] = 1,
                    ["updated"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    ["entries"] = JObject.FromObject(_entries),
                }.ToString(Newtonsoft.Json.Formatting.None);
                _dirty = 0;
            }

            string temp = _path + ".tmp";
            File.WriteAllText(temp, json, new UTF8Encoding(false));
            File.Move(temp, _path, true);
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "保存 Mod 汉化缓存失败");
        }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var obj = JObject.Parse(File.ReadAllText(_path, Encoding.UTF8));
            if (obj["entries"] is not JObject entries) return;
            foreach (var pair in entries)
            {
                string? value = pair.Value?.Value<string>();
                if (!string.IsNullOrEmpty(value)) _entries[pair.Key] = value;
            }
            _dirty = 0;
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "读取 Mod 汉化缓存失败，将从空缓存开始");
        }
    }
}

/// <summary>
/// 内置术语表：只做整串精确匹配，不替换子串，避免把句子改坏。
/// 官方译名优先以原版词表为准，这里补常见 Mod 术语。
/// </summary>
internal static class ModLangGlossary
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Creeper"] = "苦力怕",
        ["Enderman"] = "末影人",
        ["Ender Dragon"] = "末影龙",
        ["The End"] = "末地",
        ["Nether"] = "下界",
        ["Overworld"] = "主世界",
        ["Netherite"] = "下界合金",
        ["Ancient Debris"] = "远古残骸",
        ["Redstone"] = "红石",
        ["Durability"] = "耐久度",
        ["Mana"] = "法力",
        ["Mana Pool"] = "法力池",
        ["Spell"] = "法术",
        ["Spells"] = "法术",
        ["Right-click"] = "右键",
        ["Left-click"] = "左键",
        ["Right-click to open"] = "右键点击打开",
        ["Sneak"] = "潜行",
        ["Sprint"] = "疾跑",
        ["Health"] = "生命值",
        ["Hunger"] = "饥饿值",
        ["Experience"] = "经验",
        ["Enchantment"] = "附魔",
        ["Enchantments"] = "附魔",
        ["Potion"] = "药水",
        ["Inventory"] = "物品栏",
        ["Hotbar"] = "快捷栏",
        ["Stack"] = "堆叠",
        ["Stack Size"] = "堆叠数量",
        ["Cooldown"] = "冷却时间",
        ["Energy"] = "能量",
        ["Energy Storage"] = "能量存储",
        ["Fluid"] = "流体",
        ["Tank"] = "储罐",
        ["Upgrade"] = "升级",
        ["Machine"] = "机器",
        ["Recipe"] = "配方",
        ["Recipes"] = "配方",
        ["Villager"] = "村民",
        ["Zombie"] = "僵尸",
        ["Skeleton"] = "骷髅",
        ["Wither"] = "凋灵",
        ["Wither Skeleton"] = "凋灵骷髅",
        ["Piglin"] = "猪灵",
        ["Villager Trade"] = "村民交易",
        ["Spawn Egg"] = "刷怪蛋",
        ["Biome"] = "生物群系",
        ["Structure"] = "结构",
        ["Dimension"] = "维度",
        ["Chunk"] = "区块",
        ["Tick"] = "刻",
        ["GameRule"] = "游戏规则",
        ["Advancement"] = "进度",
        ["Sword"] = "剑",
        ["Pickaxe"] = "镐",
        ["Axe"] = "斧",
        ["Shovel"] = "锹",
        ["Hoe"] = "锄",
        ["Helmet"] = "头盔",
        ["Chestplate"] = "胸甲",
        ["Leggings"] = "护腿",
        ["Boots"] = "靴子",
        ["Offhand"] = "副手",
        ["Mainhand"] = "主手",
        ["Attack Damage"] = "攻击伤害",
        ["Attack Speed"] = "攻击速度",
        ["Armor"] = "护甲",
        ["Toughness"] = "韧性",
        ["Knockback"] = "击退",
        ["Fire Resistance"] = "抗火",
        ["Night Vision"] = "夜视",
        ["Regeneration"] = "生命恢复",
        ["Saturation"] = "饱和度",
    };

    public static bool TryGet(string value, out string translated) => Map.TryGetValue(value, out translated!);
}
