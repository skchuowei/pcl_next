using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Threading;
using HarmonyLib;
using MeloongCore;
using Microsoft.VisualBasic.CompilerServices;

namespace PCL
{
    /// <summary>供扩展页展示的代码扩展运行状态。</summary>
    internal class ExtMixinState
    {
        public bool Loaded = false;
        public string Error = "";
        public int Patched = 0;
        public List<string> PatchedMethods = new List<string>();
    }

    /// <summary>
    /// L1 代码扩展宿主：用 Harmony 把扩展包内的程序集加载进独立 AssemblyLoadContext，
    /// 并执行其 [HarmonyPatch] 注解。
    ///
    /// 安全边界（三闸，缺一不加载）：
    ///   1) 设置项 UiExtAllowCode 为 true（扩展页勾选，默认关）；
    ///   2) 启动参数不含 --safe-ext（安全模式，命令行即可跳过全部代码扩展）；
    ///   3) 扩展为 level=L1 且清单校验通过、entry 落在包目录内。
    ///
    /// 设计取舍（相对参考实现 PCL2-Nex 的自研 IL 织入引擎）：
    ///   - 不移植其 MixinRuntime / MixinTranspiler / AccessorProxy，也不内联其源码；
    ///   - 直接采用 Harmony 的注解式补丁（Prefix / Postfix / Transpiler / Replace 全支持），
    ///     扩展作者写 [HarmonyPatch]，宿主只负责加载、撤销与审计；
    ///   - 每个扩展独立 ALC + 独立 Harmony 实例，卸载时 UnpatchAll + Unload，失败一律隔离不拖启动。
    /// 口径见 docs/扩展规范.md §8。
    /// </summary>
    internal static class MixinHost
    {
        public const string ExtensionPoint = "mixin.patch";

        /// <summary>已加载扩展的运行记录键为扩展 id。</summary>
        private static readonly Dictionary<string, ExtMixinEntry> Loaded =
            new Dictionary<string, ExtMixinEntry>(StringComparer.OrdinalIgnoreCase);
        private static readonly object SyncRoot = new object();
        private static bool _safeMode;

        /// <summary>安全模式（--safe-ext）：跳过并卸载全部代码扩展。由 Application 在启动期设置。</summary>
        public static bool SafeMode
        {
            get { return _safeMode; }
            set
            {
                _safeMode = value;
                if (value)
                    UnloadAll("安全模式启动");
            }
        }

        /// <summary>是否允许加载代码扩展：设置项开启且非安全模式。</summary>
        public static bool AllowCode
        {
            get
            {
                if (_safeMode)
                    return false;
                try
                {
                    return Conversions.ToBoolean(Settings.Get("UiExtAllowCode"));
                }
                catch (Exception ex)
                {
                    // 启动期设置未就绪时按「关闭」处理，绝不因读取失败而放行
                    Logger.Trace($"[MixinHost] 读取 UiExtAllowCode 失败，按关闭处理：{ex.Message}");
                    return false;
                }
            }
        }

        public static int LoadedCount
        {
            get
            {
                lock (SyncRoot)
                    return Loaded.Count(e => e.Value.Error.Length == 0);
            }
        }

        /// <summary>
        /// 让宿主状态与扩展列表对齐：未启用的卸载、新启用的加载、已加载的跳过。
        /// 可重复调用（Reload / 开关切换 / 安装卸载后都会走这里）。
        /// </summary>
        public static void Sync(IEnumerable<ExtRecord> records)
        {
            lock (SyncRoot)
            {
                if (!AllowCode)
                {
                    UnloadAllLocked("代码扩展未启用");
                    return;
                }

                var desired = (records ?? Enumerable.Empty<ExtRecord>())
                    .Where(r => r != null && r.IsActive && r.Manifest != null && r.Manifest.IsCodeLevel)
                    .ToList();

                foreach (string id in Loaded.Keys.ToList())
                {
                    bool keep = desired.Any(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase));
                    if (!keep)
                        UnloadLocked(id, "扩展已禁用或已移除");
                }

                foreach (var record in desired)
                {
                    ExtMixinEntry existing = Loaded.TryGetValue(record.Id, out var e0) ? e0 : null;
                    if (existing is not null && string.Equals(existing.Dir, record.Dir, StringComparison.OrdinalIgnoreCase))
                        continue; // 已加载且目录未变
                    if (existing is not null)
                        UnloadLocked(record.Id, "扩展目录变化，重新加载");
                    LoadLocked(record);
                }
            }
        }

        /// <summary>卸载单个代码扩展并等待程序集句柄释放（供 ExtStore.Uninstall 调用）。</summary>
        public static void Unload(string id, string reason)
        {
            lock (SyncRoot)
                UnloadLocked(id, reason);
            CollectReleased();
        }

        /// <summary>卸载全部代码扩展。</summary>
        public static void UnloadAll(string reason)
        {
            lock (SyncRoot)
                UnloadAllLocked(reason);
            CollectReleased();
        }

        public static ExtMixinState GetState(string id)
        {
            lock (SyncRoot)
            {
                ExtMixinEntry entry = Loaded.TryGetValue(id, out var e) ? e : null;
                if (entry is null)
                    return new ExtMixinState();
                return new ExtMixinState
                {
                    Loaded = entry.Error.Length == 0,
                    Error = entry.Error,
                    Patched = entry.Patched,
                    PatchedMethods = entry.PatchedMethods
                };
            }
        }

        private static string OwnerId(string id)
        {
            return "pcl.next.ext." + id;
        }

        private static void LoadLocked(ExtRecord record)
        {
            var entry = new ExtMixinEntry { Id = record.Id, Dir = record.Dir };
            Loaded[record.Id] = entry;

            try
            {
                string rootFull = Path.GetFullPath(record.Dir);
                string dllFull = Path.GetFullPath(Path.Combine(rootFull, record.Manifest.Entry.Replace('/', '\\')));
                if (!PathUtils.IsParentOf(rootFull, dllFull))
                    throw new Exception("entry 指向扩展目录之外，已拒绝加载");
                if (!FileUtils.Exists(dllFull))
                    throw new Exception("入口程序集不存在：" + record.Manifest.Entry);
                if (record.Manifest.Entry.Replace('\\', '/').Contains("0Harmony", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("扩展不得自带 0Harmony.dll，Harmony 由启动器统一提供");

                entry.DllPath = dllFull;
                entry.Context = new PluginLoadContext(dllFull);
                entry.Assembly = entry.Context.LoadFromAssemblyPath(dllFull);
                entry.Harmony = new Harmony(OwnerId(record.Id));
                entry.Harmony.PatchAll(entry.Assembly);

                entry.PatchedMethods = entry.Harmony.GetPatchedMethods()
                    .Select(m => (m.DeclaringType?.FullName ?? "?") + "." + m.Name)
                    .ToList();
                entry.Patched = entry.PatchedMethods.Count;

                if (entry.Patched == 0)
                {
                    Logger.Info($"[MixinHost] 已加载代码扩展 {record.Id}，但没有任何 [HarmonyPatch] 生效（程序集已加载，patch 数为 0）");
                }
                else
                {
                    Logger.Info($"[MixinHost] 已加载代码扩展 {record.Id}：patch {entry.Patched} 个方法（" +
                                string.Join("；", entry.PatchedMethods.Take(8)) +
                                (entry.PatchedMethods.Count > 8 ? "…" : "") + "）");
                }
            }
            catch (Exception ex)
            {
                entry.Error = ex.Message;
                Logger.Warn(ex, $"[MixinHost] 加载代码扩展 {record.Id} 失败：{ex.Message}");
                // 部分 patch 可能已应用：必须把这一份全部撤销后再丢弃
                try
                {
                    entry.Harmony?.UnpatchAll(OwnerId(record.Id));
                }
                catch (Exception ex2)
                {
                    Logger.Warn(ex2, $"[MixinHost] 回滚扩展 {record.Id} 的补丁失败");
                }
                try
                {
                    entry.Context?.Unload();
                }
                catch (Exception ex3)
                {
                    Logger.Warn(ex3, $"[MixinHost] 回滚扩展 {record.Id} 的程序集上下文失败");
                }
                entry.Context = null;
                entry.Assembly = null;
                entry.Harmony = null;
            }
        }

        private static void UnloadLocked(string id, string reason)
        {
            ExtMixinEntry entry = Loaded.TryGetValue(id, out var e) ? e : null;
            if (entry is null)
                return;
            Loaded.Remove(id);
            try
            {
                entry.Harmony?.UnpatchAll(OwnerId(id));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, $"撤销代码扩展 {id} 的补丁失败");
            }
            try
            {
                entry.Context?.Unload();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, $"卸载代码扩展 {id} 的程序集上下文失败");
            }
            entry.Context = null;
            entry.Assembly = null;
            entry.Harmony = null;
            Logger.Info($"[MixinHost] 已卸载代码扩展 {id}（{reason}）");
        }

        private static void UnloadAllLocked(string reason)
        {
            if (Loaded.Count == 0)
                return;
            foreach (string id in Loaded.Keys.ToList())
                UnloadLocked(id, reason);
        }

        /// <summary>可回收 ALC 需要 GC 才真正释放文件句柄（卸载扩展包前的删除依赖这一步）。</summary>
        private static void CollectReleased()
        {
            for (int i = 0; i < 6; i++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                Thread.Sleep(30);
            }
        }
    }

    internal class ExtMixinEntry
    {
        public string Id = "";
        public string Dir = "";
        public string DllPath = "";
        public PluginLoadContext Context;
        public Assembly Assembly;
        public Harmony Harmony;
        public string Error = "";
        public int Patched = 0;
        public List<string> PatchedMethods = new List<string>();
    }

    /// <summary>
    /// 扩展专用加载上下文：可回收；依赖从扩展自己的 lib/ 解析；
    /// 0Harmony 一律回落到宿主那份，保证「一份 Harmony、一份静态补丁表」。
    /// </summary>
    internal sealed class PluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver _resolver;

        public PluginLoadContext(string dllPath)
            : base("ext:" + Path.GetFileNameWithoutExtension(dllPath), isCollectible: true)
        {
            _resolver = new AssemblyDependencyResolver(dllPath);
        }

        protected override Assembly Load(AssemblyName assemblyName)
        {
            if (string.Equals(assemblyName.Name, "0Harmony", StringComparison.OrdinalIgnoreCase))
                return null;
            string path = _resolver.ResolveAssemblyToPath(assemblyName);
            if (path is null)
                return null; // 回落默认上下文（宿主程序集 / BCL）
            return LoadFromAssemblyPath(path);
        }

        protected override IntPtr LoadUnmanagedDll(string unmanagedDllName)
        {
            string path = _resolver.ResolveUnmanagedDllToPath(unmanagedDllName);
            return path is null ? IntPtr.Zero : LoadUnmanagedDllFromPath(path);
        }
    }
}
