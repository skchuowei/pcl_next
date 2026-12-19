using System;
using System.Collections.Generic;
using System.Linq;
using MeloongCore;

namespace PCL
{
    /// <summary>扩展页要展示的一条外部工具绑定。</summary>
    internal class ExtToolBinding
    {
        public ExtRecord Record;
        public ExtToolDecl Tool;
    }

    /// <summary>一条当前生效的官方补丁绑定（扩展记录 + 补丁声明）。</summary>
    internal class ExtHotfixBinding
    {
        public ExtRecord Record;
        public ExtHotfixDecl Decl;
    }

    /// <summary>
    /// 声明式扩展的运行时投影：只把「已启用且清单合法」的扩展合成成运行时参数，
    /// 由下载链路（ModDownload）、启动链路（ModLaunch）与扩展页读取。
    ///
    /// 这里不含任何第三方代码执行：所有值都在安装期由 plugin.json 静态解析得到。
    /// </summary>
    internal static class ExtRuntime
    {
        /// <summary>生效的镜像根地址（无尾斜杠）。空串表示不覆盖默认镜像。</summary>
        public static string MirrorBase { get; private set; } = "";
        /// <summary>生效的镜像来源扩展 id（用于 UI 说明）。</summary>
        public static string MirrorSource { get; private set; } = "";

        /// <summary>附加到 JVM 参数末尾的模板（原始写法，调用处过 ArgumentReplace）。</summary>
        public static string JvmArgs { get; private set; } = "";
        /// <summary>附加到游戏参数末尾的模板。</summary>
        public static string GameArgs { get; private set; } = "";

        /// <summary>已启用扩展提供的全部外部工具。</summary>
        public static List<ExtToolBinding> Tools { get; } = new List<ExtToolBinding>();

        /// <summary>当前 Next 版本适用的全部官方补丁（已启用、清单合法、版本区间匹配）。</summary>
        public static List<ExtHotfixBinding> Hotfixes { get; } = new List<ExtHotfixBinding>();

        /// <summary>由 ExtStore 在扫描 / 启用禁用 / 安装卸载后调用，重算全部投影值。</summary>
        public static void Rebuild(IEnumerable<ExtRecord> records)
        {
            MirrorBase = "";
            MirrorSource = "";
            JvmArgs = "";
            GameArgs = "";
            Tools.Clear();
            Hotfixes.Clear();

            try
            {
                var active = (records ?? Enumerable.Empty<ExtRecord>())
                    .Where(r => r is not null && r.IsActive && r.Manifest is not null)
                    .OrderBy(r => r.Id, StringComparer.Ordinal)
                    .ToList();

                // 镜像：权重高者优先，同权重按 id 字典序（E1 只让一个镜像生效，避免多镜像竞速带来的歧义）
                var mirror = active
                    .Where(r => r.Manifest.HasMirror && ExtManifest.IsHttpUrl(r.Manifest.Mirror.Base))
                    .OrderByDescending(r => r.Manifest.Mirror.Weight)
                    .ThenBy(r => r.Id, StringComparer.Ordinal)
                    .FirstOrDefault();
                if (mirror is not null)
                {
                    MirrorBase = mirror.Manifest.Mirror.Base.TrimEnd('/');
                    MirrorSource = mirror.Id;
                }

                // 启动参数：按 id 顺序拼接，保持可复现
                JvmArgs = string.Join(" ", active
                    .Select(r => r.Manifest.LaunchArgs?.Jvm ?? "")
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s.Trim()));
                GameArgs = string.Join(" ", active
                    .Select(r => r.Manifest.LaunchArgs?.Game ?? "")
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Select(s => s.Trim()));

                foreach (var record in active)
                {
                    foreach (var tool in record.Manifest.Tools)
                        Tools.Add(new ExtToolBinding { Record = record, Tool = tool });

                    if (record.Manifest.HasHotfix &&
                        record.Manifest.Hotfix.IsCompatibleWith(ModBase.VersionCode))
                    {
                        Hotfixes.Add(new ExtHotfixBinding { Record = record, Decl = record.Manifest.Hotfix });
                    }
                }
            }
            catch (Exception ex)
            {
                // 投影失败时回退到「全部不生效」，宁可丢功能也不让启动器带着半截状态跑
                MirrorBase = "";
                MirrorSource = "";
                JvmArgs = "";
                GameArgs = "";
                Tools.Clear();
                Hotfixes.Clear();
                Logger.Warn(ex, "计算声明式扩展运行参数失败，本次不应用任何扩展");
            }
        }

        /// <summary>
        /// 把 BMCLAPI 前缀改写成扩展声明的镜像根。
        /// 约定：镜像站路径布局与 BMCLAPI 一致（/assets、/maven、/libraries、根路径 meta），
        /// 否则会拼出 404 地址——这条约定写进了 docs/扩展规范.md。
        /// </summary>
        public static string RewriteMirrorUrl(string url)
        {
            if (string.IsNullOrEmpty(MirrorBase) || string.IsNullOrEmpty(url))
                return url;
            if (!url.Contains("bmclapi2.bangbang93.com", StringComparison.OrdinalIgnoreCase))
                return url;
            return url
                .Replace("https://bmclapi2.bangbang93.com", MirrorBase, StringComparison.OrdinalIgnoreCase)
                .Replace("http://bmclapi2.bangbang93.com", MirrorBase, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>对一组镜像地址批量应用 RewriteMirrorUrl（保持顺序、去重交给调用方）。</summary>
        public static IEnumerable<string> RewriteMirrorUrls(IEnumerable<string> urls)
        {
            if (urls is null)
                return Enumerable.Empty<string>();
            return MirrorBase.Length == 0 ? urls : urls.Select(RewriteMirrorUrl);
        }

        /// <summary>当前是否有任何声明式扩展在生效（供页面展示）。</summary>
        public static bool HasAnyApplied => MirrorBase.Length > 0 || JvmArgs.Length > 0 || GameArgs.Length > 0 || Tools.Count > 0 || Hotfixes.Count > 0;
    }
}
