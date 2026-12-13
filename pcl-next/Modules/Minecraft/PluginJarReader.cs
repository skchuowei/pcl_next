using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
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
                    return new PluginJarInfo
                    {
                        Name = JsonName,
                        Version = (string)Json["version"],
                        Platform = Platform
                    };
                }
                var Fields = ReadFlatYaml(Text);
                Fields.TryGetValue("name", out var Name);
                if (string.IsNullOrWhiteSpace(Name))
                    continue;
                Fields.TryGetValue("version", out var Version);
                Fields.TryGetValue("api-version", out var ApiVersion);
                return new PluginJarInfo
                {
                    Name = Name,
                    Version = Version,
                    Platform = Platform,
                    ApiVersion = ApiVersion
                };
            }
            return null;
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