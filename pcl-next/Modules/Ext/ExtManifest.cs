using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using MeloongCore;
using Newtonsoft.Json.Linq;

namespace PCL
{
    /// <summary>
    /// 扩展清单（plugin.json）的解析与校验。
    ///
    /// L0（声明式）：只提供数据（镜像源 / 启动参数 / 外部工具），不加载程序集、不授予能力。
    /// L1（代码级 Mixin）：额外允许 entry 指向包内程序集，由 MixinHost 用 Harmony 加载并打补丁；
    ///   真正是否加载还受「扩展页开关 + 非安全模式」双重约束，默认关闭。
    /// capabilities 在 L0 / L1 都拒绝——能力授予属于 E3，宿主就位前不开放。
    /// 规则口径见 docs/扩展规范.md §8 与 docs/plans/计划-扩展系统.md §5.3/§5.5。
    /// </summary>
    internal class ExtManifest
    {
        /// <summary>清单 schema 版本。只有 1 合法，升级需改这里并同步文档。</summary>
        public int Schema = 1;
        public string Id = "";
        public string Name = "";
        public string Version = "";
        public string Sdk = "1.0";
        public string Level = "L0";
        public string Description = "";
        public string Homepage = "";
        public string License = "";
        public string Icon = "";
        /// <summary>
        /// 代码级扩展的入口程序集（包内相对路径，仅 level=L1 合法）。
        /// 是否真的加载由 MixinHost 决定（默认关闭）。
        /// </summary>
        public string Entry = "";
        /// <summary>L1 扩展自查表：声明它会 patch 哪些目标（Type 或 Type.Method），仅用于展示与审计。</summary>
        public List<string> MixinAllow = new List<string>();
        public List<string> Capabilities = new List<string>();
        /// <summary>扩展点声明，只能是 KnownExtensions 白名单内的项。</summary>
        public List<string> Extensions = new List<string>();

        /// <summary>声明式：镜像源（接入 ModDownload.DlSourceOrder）。</summary>
        public ExtMirrorDecl Mirror = null;
        /// <summary>声明式：启动参数模板（接入 ModLaunch 的 JVM / 游戏参数）。</summary>
        public ExtLaunchArgsDecl LaunchArgs = null;
        /// <summary>声明式：外部工具（只在扩展页内、经用户二次确认后执行）。</summary>
        public List<ExtToolDecl> Tools = new List<ExtToolDecl>();

        /// <summary>E1 支持的全部扩展点词表。出现表外项一律拒绝，防止拼写绕过。</summary>
        public static readonly string[] KnownExtensions =
        {
            "download.source",   // 镜像源
            "launch.args",       // 启动参数模板
            "external.tool",     // 外部工具
            "theme.pack",        // 主题资源包（E1 仅识别，不应用：配色受 AGENTS §十一 锁）
            "icon.pack",         // 图标资源包（E1 仅识别，不应用）
            "modpack.source",    // 整合包来源（预留 E2）
            "mixin.patch"        // L1 代码级补丁（需 entry + 扩展页开关）
        };

        /// <summary>当前会生效的扩展点（L1 的 mixin.patch 还要额外满足开关条件）。</summary>
        public static readonly string[] AppliedExtensions =
            { "download.source", "launch.args", "external.tool", "mixin.patch" };

        /// <summary>是否为代码级（L1）扩展：需要宿主加载程序集。</summary>
        public bool IsCodeLevel => Level == "L1";

        private static readonly Regex IdRegex = new Regex(@"^[a-z0-9][a-z0-9._-]{1,63}$", RegexOptions.CultureInvariant);
        private static readonly Regex VersionRegex = new Regex(@"^[0-9]+(\.[0-9]+){0,3}([-+][0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant);
        private static readonly Regex SdkRegex = new Regex(@"^[0-9]+(\.[0-9]+)?$", RegexOptions.CultureInvariant);

        /// <summary>供市场层复用的 id 规则（与包内清单一字不差，避免两处各写一份）。</summary>
        public static bool IsValidId(string id) => !string.IsNullOrEmpty(id) && IdRegex.IsMatch(id);

        /// <summary>供市场层复用的版本号规则。</summary>
        public static bool IsValidVersion(string version) => !string.IsNullOrEmpty(version) && VersionRegex.IsMatch(version);

        /// <summary>本扩展当前是否会真正生效（只看已应用的扩展点）。</summary>
        public IEnumerable<string> AppliedPoints => Extensions.Where(e => AppliedExtensions.Contains(e));

        /// <summary>本扩展已识别但当前不生效的扩展点（用于 UI 如实标注）。</summary>
        public IEnumerable<string> PendingPoints => Extensions.Where(e => !AppliedExtensions.Contains(e));

        public bool HasMirror => Mirror is not null;
        public bool HasLaunchArgs => LaunchArgs is not null && !LaunchArgs.IsEmpty;
        public bool HasTools => Tools.Count > 0;

        /// <summary>
        /// 解析并校验清单。失败时返回 null 并给出用户可读的原因（该原因会直接显示在扩展页）。
        /// </summary>
        public static ExtManifest Parse(string json, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "plugin.json 内容为空";
                return null;
            }

            JObject root;
            try
            {
                root = JObject.Parse(json);
            }
            catch (Exception ex)
            {
                error = "plugin.json 不是合法的 JSON：" + ex.Message;
                return null;
            }

            var manifest = new ExtManifest();

            // schema：主版本不同即不兼容
            int schema = ReadInt(root, "schema", 1);
            if (schema != 1)
            {
                error = $"不支持的清单 schema={schema}，本版本只接受 schema=1";
                return null;
            }
            manifest.Schema = schema;

            manifest.Id = ReadString(root, "id").Trim();
            if (!IdRegex.IsMatch(manifest.Id))
            {
                error = "id 必须是小写 ASCII 标识（a-z0-9 . _ -），长度 2–64，例如 example.mirror-pack";
                return null;
            }

            manifest.Name = ReadString(root, "name").Trim();
            if (string.IsNullOrEmpty(manifest.Name))
                manifest.Name = manifest.Id;

            manifest.Version = ReadString(root, "version").Trim();
            if (!VersionRegex.IsMatch(manifest.Version))
            {
                error = "version 不符合版本号格式，例如 1.0.0";
                return null;
            }

            manifest.Sdk = ReadString(root, "sdk", "1.0").Trim();
            if (!SdkRegex.IsMatch(manifest.Sdk))
            {
                error = "sdk 必须是 主.次 形式，例如 1.0";
                return null;
            }

            manifest.Level = ReadString(root, "level", "L0").Trim().ToUpperInvariant();
            if (manifest.Level != "L0" && manifest.Level != "L1")
            {
                error = $"不支持的 level={manifest.Level}：本版本只有 L0（声明式）与 L1（代码级 Mixin，需在扩展页显式开启）两种。" +
                        "L1 以上的能力授予（E3）尚未开放。";
                return null;
            }

            manifest.Description = ReadString(root, "description").Trim();
            manifest.License = ReadString(root, "license").Trim();
            manifest.Icon = ReadString(root, "icon").Trim();

            manifest.Homepage = ReadString(root, "homepage").Trim();
            if (!string.IsNullOrEmpty(manifest.Homepage) && !IsHttpUrl(manifest.Homepage))
            {
                error = "homepage 必须是 http(s) 地址";
                return null;
            }

            // entry：L0 绝不加载程序集；L1 必须给出包内 .dll
            manifest.Entry = ReadString(root, "entry").Trim();
            if (manifest.Level == "L0")
            {
                if (!string.IsNullOrEmpty(manifest.Entry))
                {
                    error = "L0 声明式扩展不执行代码，不允许声明 entry；若要提供代码级扩展请把 level 设为 L1。";
                    return null;
                }
            }
            else
            {
                if (string.IsNullOrEmpty(manifest.Entry))
                {
                    error = "level=L1 必须声明 entry（包内程序集相对路径，例如 lib/MyExt.dll）";
                    return null;
                }
                string entryError = ValidateRelativePath(manifest.Entry, "entry");
                if (entryError is not null)
                {
                    error = entryError;
                    return null;
                }
                if (PathUtils.GetExtension(manifest.Entry) != "dll")
                {
                    error = "entry 必须指向 .dll 程序集";
                    return null;
                }
            }

            // capabilities：L0 / L1 都拒绝（能力授予属于 E3，宿主与权限模型就位前不开放）
            foreach (var capability in ReadStringArray(root, "capabilities"))
            {
                if (!string.IsNullOrWhiteSpace(capability))
                {
                    error = $"尚未开放能力授予（E3），不允许声明 capabilities（发现 {capability}）";
                    return null;
                }
            }

            // extensions：词表白名单
            foreach (var point in ReadStringArray(root, "extensions"))
            {
                string point2 = point.Trim();
                if (string.IsNullOrEmpty(point2))
                    continue;
                if (!KnownExtensions.Contains(point2))
                {
                    error = $"未知扩展点 {point2}，可用项见 docs/扩展规范.md §3";
                    return null;
                }
                if (!manifest.Extensions.Contains(point2))
                    manifest.Extensions.Add(point2);
            }
            if (manifest.Extensions.Count == 0)
            {
                error = "extensions 为空：至少声明一个扩展点，否则安装后不会有任何效果";
                return null;
            }

            // L1 ↔ mixin.patch 双向绑定：代码级扩展必须走 mixin.patch，反之亦然
            if (manifest.IsCodeLevel && !manifest.Extensions.Contains("mixin.patch"))
            {
                error = "level=L1 必须在 extensions 中声明 mixin.patch";
                return null;
            }
            if (manifest.Extensions.Contains("mixin.patch") && !manifest.IsCodeLevel)
            {
                error = "声明了 mixin.patch 但 level 不是 L1（代码级扩展请把 level 设为 L1）";
                return null;
            }

            // mixin.allow：扩展自查表（只用于展示与审计，不构成强制白名单——
            // Harmony 的 patch 能力本身不设限，真正的边界是「默认不加载 + 用户显式开启」）
            if (root["mixin"] is JObject mixinJson)
            {
                foreach (var target in ReadStringArray(mixinJson, "allow"))
                {
                    string targetName = target.Trim();
                    if (string.IsNullOrEmpty(targetName))
                        continue;
                    if (targetName.Length > 200)
                    {
                        error = "mixin.allow 单项过长（上限 200 字符）";
                        return null;
                    }
                    if (!manifest.MixinAllow.Contains(targetName))
                        manifest.MixinAllow.Add(targetName);
                }
            }

            // 镜像源
            if (root["mirror"] is JObject mirrorJson)
            {
                string mirrorBase = ReadString(mirrorJson, "base").Trim();
                if (!IsHttpUrl(mirrorBase))
                {
                    error = "mirror.base 必须是 http(s) 地址";
                    return null;
                }
                manifest.Mirror = new ExtMirrorDecl
                {
                    Base = mirrorBase.TrimEnd('/'),
                    Weight = ReadInt(mirrorJson, "weight", 0),
                    Name = ReadString(mirrorJson, "name").Trim()
                };
                if (!manifest.Extensions.Contains("download.source"))
                    manifest.Extensions.Add("download.source");
            }
            if (manifest.Extensions.Contains("download.source") && manifest.Mirror is null)
            {
                error = "声明了 download.source 但没有 mirror.base";
                return null;
            }

            // 启动参数模板
            if (root["launchArgs"] is JObject argsJson)
            {
                string jvm = ReadString(argsJson, "jvm").Trim();
                string game = ReadString(argsJson, "game").Trim();
                if (jvm.Length > 4096 || game.Length > 4096)
                {
                    error = "launchArgs 过长（单段上限 4096 字符）";
                    return null;
                }
                if (jvm.IndexOf('\n') >= 0 || jvm.IndexOf('\r') >= 0 ||
                    game.IndexOf('\n') >= 0 || game.IndexOf('\r') >= 0)
                {
                    error = "launchArgs 不得包含换行";
                    return null;
                }
                manifest.LaunchArgs = new ExtLaunchArgsDecl { Jvm = jvm, Game = game };
                if (!manifest.LaunchArgs.IsEmpty && !manifest.Extensions.Contains("launch.args"))
                    manifest.Extensions.Add("launch.args");
            }
            if (manifest.Extensions.Contains("launch.args") && !manifest.HasLaunchArgs)
            {
                error = "声明了 launch.args 但 launchArgs.jvm / game 都为空";
                return null;
            }

            // 外部工具
            if (root["tools"] is JArray toolsJson)
            {
                foreach (var token in toolsJson)
                {
                    if (token is not JObject toolJson)
                        continue;
                    var tool = new ExtToolDecl
                    {
                        Id = ReadString(toolJson, "id").Trim(),
                        Name = ReadString(toolJson, "name").Trim(),
                        Path = ReadString(toolJson, "path").Trim(),
                        Args = ReadString(toolJson, "args").Trim(),
                        Description = ReadString(toolJson, "description").Trim()
                    };
                    if (string.IsNullOrEmpty(tool.Id))
                    {
                        error = "tools[].id 不能为空";
                        return null;
                    }
                    if (string.IsNullOrEmpty(tool.Name))
                        tool.Name = tool.Id;
                    string pathError = ValidateRelativePath(tool.Path, "tools[].path");
                    if (pathError is not null)
                    {
                        error = pathError;
                        return null;
                    }
                    if (tool.Args.Length > 2048 || tool.Args.IndexOf('\n') >= 0 || tool.Args.IndexOf('\r') >= 0)
                    {
                        error = "tools[].args 过长或包含换行";
                        return null;
                    }
                    if (manifest.Tools.Any(t => t.Id == tool.Id))
                    {
                        error = $"tools[].id 重复：{tool.Id}";
                        return null;
                    }
                    manifest.Tools.Add(tool);
                }
                if (manifest.Tools.Count > 0 && !manifest.Extensions.Contains("external.tool"))
                    manifest.Extensions.Add("external.tool");
            }
            if (manifest.Extensions.Contains("external.tool") && manifest.Tools.Count == 0)
            {
                error = "声明了 external.tool 但 tools 为空";
                return null;
            }

            return manifest;
        }

        /// <summary>
        /// 校验包内相对路径：必须相对、不得含 ..、不得是盘符或绝对路径。
        /// 返回 null 表示合法，否则返回原因。
        /// </summary>
        public static string ValidateRelativePath(string path, string field)
        {
            if (string.IsNullOrEmpty(path))
                return $"{field} 不能为空";
            if (path.Contains(".."))
                return $"{field} 不得包含 ..（禁止路径穿越）";
            if (Path.IsPathRooted(path))
                return $"{field} 必须是包内相对路径";
            if (path.IndexOf(':') >= 0)
                return $"{field} 不得包含盘符或冒号";
            if (path.IndexOf('\0') >= 0)
                return $"{field} 含非法字符";
            return null;
        }

        public static bool IsHttpUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
                return false;
            if (!(url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                  url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
                return false;
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                   (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }

        private static string ReadString(JObject root, string key, string fallback = "")
        {
            var token = root[key];
            if (token is null || token.Type == JTokenType.Null)
                return fallback;
            return token.Type == JTokenType.String ? token.Value<string>() : token.ToString();
        }

        private static int ReadInt(JObject root, string key, int fallback)
        {
            var token = root[key];
            if (token is null || token.Type == JTokenType.Null)
                return fallback;
            try
            {
                return token.Value<int>();
            }
            catch
            {
                return fallback;
            }
        }

        private static IEnumerable<string> ReadStringArray(JObject root, string key)
        {
            var token = root[key];
            if (token is not JArray array)
                return Array.Empty<string>();
            return array.Where(t => t.Type == JTokenType.String).Select(t => t.Value<string>());
        }
    }

    /// <summary>镜像源声明。base 是镜像根地址，weight 越大越优先。</summary>
    internal class ExtMirrorDecl
    {
        public string Base = "";
        public int Weight = 0;
        public string Name = "";
    }

    /// <summary>启动参数模板声明。变量写法与启动器一致（${...}），由 ModMain.ArgumentReplace 展开。</summary>
    internal class ExtLaunchArgsDecl
    {
        public string Jvm = "";
        public string Game = "";

        public bool IsEmpty => string.IsNullOrWhiteSpace(Jvm) && string.IsNullOrWhiteSpace(Game);
    }

    /// <summary>外部工具声明。path 必须是包内相对路径。</summary>
    internal class ExtToolDecl
    {
        public string Id = "";
        public string Name = "";
        public string Path = "";
        public string Args = "";
        public string Description = "";
    }
}
