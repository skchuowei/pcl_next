using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using MeloongCore;
using Newtonsoft.Json.Linq;

namespace PCL
{
    /// <summary>
    /// 插件 jar 清单里能读到的信息。读不到时整条为 null，由调用方回退到文件名。
    /// </summary>
    public sealed class PluginJarInfo
    {
        public string Name { get; init; }
        public string Version { get; init; }
        /// <summary>清单类型对应的平台，例如 Bukkit / Paper / BungeeCord / Velocity。</summary>
        public string Platform { get; init; }
        /// <summary>plugin.yml 的 api-version，可能为空。</summary>
        public string ApiVersion { get; init; }
        /// <summary>硬依赖（plugin.yml 的 depend / bungee.yml 的 depends / paper 的 required 依赖）。</summary>
        public IReadOnlyList<string> Depends { get; init; } = Array.Empty<string>();
        /// <summary>软依赖（softdepend / paper 的 required: false）。</summary>
        public IReadOnlyList<string> SoftDepends { get; init; } = Array.Empty<string>();

        public string Describe()
        {
            var Parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Name)) Parts.Add(Name);
            if (!string.IsNullOrWhiteSpace(Version)) Parts.Add("v" + Version);
            if (!string.IsNullOrWhiteSpace(Platform)) Parts.Add(Platform);
            if (!string.IsNullOrWhiteSpace(ApiVersion)) Parts.Add("api " + ApiVersion);
            return string.Join(" · ", Parts);
        }
    }

    /// <summary>
    /// 从插件 jar 中读取清单（plugin.yml / paper-plugin.yml / bungee.yml / velocity-plugin.json）。
    /// 只解析顶层的 name / version / api-version，不引入完整 YAML 解析器。
    /// </summary>
    public static class PluginJarReader
    {
        private static readonly (string Entry, string Platform)[] Manifests =
        [
            ("plugin.yml", "Bukkit"),
            ("paper-plugin.yml", "Paper"),
            ("bungee.yml", "BungeeCord"),
            ("velocity-plugin.json", "Velocity")
        ];

        private static readonly Dictionary<string, (DateTime Stamp, PluginJarInfo Info)> Cache =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>读取插件元信息；不是有效 jar 或没有清单时返回 null。</summary>
        public static PluginJarInfo Read(string jarPath)
        {
            try
            {
                var Stamp = File.GetLastWriteTimeUtc(jarPath);
                if (Cache.TryGetValue(jarPath, out var Cached) && Cached.Stamp == Stamp)
                    return Cached.Info;

                var Info = ReadCore(jarPath);
                Cache[jarPath] = (Stamp, Info);
                return Info;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, $"读取插件元信息失败：{jarPath}");
                return null;
            }
        }

        private static PluginJarInfo ReadCore(string jarPath)
        {
            using var Archive = ZipFile.OpenRead(jarPath);
            foreach (var (EntryName, Platform) in Manifests)
            {
                var Entry = Archive.GetEntry(EntryName);
                if (Entry is null)
                    continue;
                using var Reader = new StreamReader(Entry.Open(), Encoding.UTF8);
                var Text = Reader.ReadToEnd();
                if (EntryName.EndsWith(".json", StringComparison.Ordinal))
                {
                    var Json = JObject.Parse(Text);
                    var JsonName = (string)Json["name"] ?? (string)Json["id"];
                    if (string.IsNullOrWhiteSpace(JsonName))
                        continue;
                    var Hard = new List<string>();
                    var Soft = new List<string>();
                    if (Json["dependencies"] is JArray Dependencies)
                    {
                        foreach (var Dependency in Dependencies.OfType<JObject>())
                        {
                            var Id = (string)Dependency["id"] ?? (string)Dependency["name"];
                            if (string.IsNullOrWhiteSpace(Id))
                                continue;
                            var Optional = Dependency["optional"]?.Value<bool>() ?? false;
                            (Optional ? Soft : Hard).Add(Id);
                        }
                    }
                    return new PluginJarInfo
                    {
                        Name = JsonName,
                        Version = (string)Json["version"],
                        Platform = Platform,
                        Depends = Hard,
                        SoftDepends = Soft
                    };
                }
                var Fields = ReadFlatYaml(Text);
                Fields.TryGetValue("name", out var Name);
                if (string.IsNullOrWhiteSpace(Name))
                    continue;
                Fields.TryGetValue("version", out var Version);
                Fields.TryGetValue("api-version", out var ApiVersion);
                var (Depends, SoftDepends) = ReadYamlDependencies(Text);
                return new PluginJarInfo
                {
                    Name = Name,
                    Version = Version,
                    Platform = Platform,
                    ApiVersion = ApiVersion,
                    Depends = Depends,
                    SoftDepends = SoftDepends
                };
            }
            return null;
        }

        /// <summary>
        /// 读取依赖声明。兼容三种写法：
        /// plugin.yml / bungee.yml 的 depend / depends（方括号或每行 - 项）、
        /// paper-plugin.yml 的 dependencies 映射（required: false 记为软依赖）、
        /// 以及少数插件把 dependencies 写成简单列表的情况。
        /// </summary>
        private static (List<string> Hard, List<string> Soft) ReadYamlDependencies(string Text)
        {
            var Hard = new List<string>();
            var Soft = new List<string>();
            var Lines = Text.Replace("\r\n", "\n").Split('\n');
            for (var i = 0; i < Lines.Length; i++)
            {
                var Line = Lines[i].TrimEnd('\r');
                if (Line.Length == 0 || Line[0] == ' ' || Line[0] == '\t' || Line[0] == '#')
                    continue;
                var Colon = Line.IndexOf(':');
                if (Colon <= 0)
                    continue;
                var Key = Line[..Colon].Trim().ToLowerInvariant();
                var Rest = Line[(Colon + 1)..].Trim();
                switch (Key)
                {
                    case "depend":
                    case "depends":
                        CollectList(Lines, ref i, Rest, Hard);
                        break;
                    case "softdepend":
                    case "softdepends":
                        CollectList(Lines, ref i, Rest, Soft);
                        break;
                    case "dependencies":
                        CollectDependencies(Lines, ref i, Rest, Hard, Soft);
                        break;
                }
            }
            return (Hard, Soft);
        }

        /// <summary>读取 `key: [A, B]`、`key: A` 或 `key:` 后跟缩进的 `- A` 列表。</summary>
        private static void CollectList(string[] Lines, ref int Index, string Rest, List<string> Target)
        {
            if (Rest.Length > 0)
            {
                if (Rest[0] == '[')
                {
                    var Body = Rest.TrimStart('[').TrimEnd(']');
                    foreach (var Part in Body.Split(','))
                        AddValue(Target, Part);
                    return;
                }
                if (Rest[0] != '{')
                    AddValue(Target, Rest);
                return;
            }

            var Next = Index + 1;
            for (; Next < Lines.Length; Next++)
            {
                var Line = Lines[Next];
                var Trimmed = Line.Trim();
                if (Trimmed.Length == 0)
                    continue;
                if (!char.IsWhiteSpace(Line[0]))
                    break;
                if (Trimmed[0] == '-')
                    AddValue(Target, Trimmed[1..]);
            }
            Index = Next - 1;
        }

        /// <summary>
        /// paper-plugin.yml 的 dependencies 是「section → 插件名 → 属性」三级映射；
        /// 也兼容直接写成 `- 名称` 的简单列表。
        /// </summary>
        private static void CollectDependencies(string[] Lines, ref int Index, string Rest,
            List<string> Hard, List<string> Soft)
        {
            if (Rest.Length > 0)
            {
                CollectList(Lines, ref Index, Rest, Hard);
                return;
            }

            string? PendingName = null;
            var PendingRequired = true;
            var Next = Index + 1;
            for (; Next < Lines.Length; Next++)
            {
                var Line = Lines[Next];
                var Trimmed = Line.Trim();
                if (Trimmed.Length == 0)
                    continue;
                if (!char.IsWhiteSpace(Line[0]))
                    break;

                var Indent = Line.Length - Line.TrimStart(' ').Length;
                if (Trimmed[0] == '-')
                {
                    var Item = Trimmed[1..].Trim();
                    if (Item.StartsWith("name:", StringComparison.OrdinalIgnoreCase))
                        Item = Item[5..].Trim();
                    AddValue(Hard, Item);
                    continue;
                }

                var Colon = Trimmed.IndexOf(':');
                if (Colon <= 0)
                    continue;
                var Key = Trimmed[..Colon].Trim();
                var Value = Trimmed[(Colon + 1)..].Trim();

                if (Indent <= 2)
                {
                    Flush();
                    continue;
                }
                if (Indent <= 4)
                {
                    Flush();
                    PendingName = Key;
                    PendingRequired = true;
                    continue;
                }
                if (Key.Equals("required", StringComparison.OrdinalIgnoreCase))
                    PendingRequired = !Value.Equals("false", StringComparison.OrdinalIgnoreCase);
                else if (Key.Equals("optional", StringComparison.OrdinalIgnoreCase))
                    PendingRequired = !Value.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
            Flush();
            Index = Next - 1;

            void Flush()
            {
                if (PendingName is null)
                    return;
                AddValue(PendingRequired ? Hard : Soft, PendingName);
                PendingName = null;
            }
        }

        private static void AddValue(List<string> Target, string Raw)
        {
            var Value = Raw.Trim().Trim('\'', '"');
            if (Value.Length == 0)
                return;
            if (!Target.Contains(Value, StringComparer.OrdinalIgnoreCase))
                Target.Add(Value);
        }

        /// <summary>
        /// 只取顶层键值：插件清单的 name / version / api-version 都在第一层，
        /// 缩进行（authors、commands 等）直接跳过。
        /// </summary>
        private static Dictionary<string, string> ReadFlatYaml(string Text)
        {
            var Result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var RawLine in Text.Split('\n'))
            {
                var Line = RawLine.TrimEnd('\r');
                if (Line.Length == 0 || Line[0] == ' ' || Line[0] == '\t' || Line[0] == '#')
                    continue;
                var Index = Line.IndexOf(':');
                if (Index <= 0)
                    continue;
                var Key = Line[..Index].Trim();
                var Value = Line[(Index + 1)..].Trim().Trim('\'', '"');
                if (Key.Length > 0)
                    Result[Key] = Value;
            }
            return Result;
        }
    }
}