using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MeloongCore;
using PCL.Download.Servers;

namespace PCL
{
    /// <summary>
    /// 服务器自动任务后台调度（P3）：自动备份世界、运行中定时重启。
    /// 每 30 秒扫描一次已登记服务器；同一时刻只执行一项任务，避免备份与重启撞车。
    /// 时间基准持久化在 .pcl-server.json，重启启动器后不会重置周期。
    /// </summary>
    public static class ModServerAutomation
    {
        private static readonly SemaphoreSlim Gate = new(1, 1);
        private static Timer? _timer;
        private static int _started;

        /// <summary>自动任务修改了元数据或备份/重启完成后触发（可能在后台线程）。</summary>
        public static event Action? Changed;

        public static void Start()
        {
            if (Interlocked.Exchange(ref _started, 1) == 1) return;
            _timer = new Timer(_ => _ = TickSafeAsync(), null, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));
        }

        private static async Task TickSafeAsync()
        {
            try
            {
                await TickAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "服务器自动任务调度异常");
            }
        }

        /// <summary>立即执行一轮调度检查（测试/手动触发入口）。</summary>
        public static async Task TickAsync()
        {
            if (!await Gate.WaitAsync(0).ConfigureAwait(false)) return;
            try
            {
                var servers = LoadAllServers();
                foreach (var server in servers)
                {
                    try
                    {
                        await ProcessAutoBackupAsync(server).ConfigureAwait(false);
                        await ProcessAutoRestartAsync(server).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, $"服务器自动任务执行失败：{server.Name}");
                    }
                }
            }
            finally
            {
                Gate.Release();
            }
        }

        private static IReadOnlyList<ModServer> LoadAllServers()
        {
            var result = new List<ModServer>();
            foreach (var root in ModServerRegistry.GetRoots())
            {
                foreach (var scanned in ModServerRegistry.ScanServers(root))
                {
                    // 页面持有的 Selected 是同一个 UI 对象，更新它可立即反映到状态文字；
                    // 其余服务器用扫描出来的新对象即可。
                    var selected = ModServerRegistry.Selected;
                    result.Add(selected is not null && PathUtils.IsSame(selected.Path, scanned.Path) ? selected : scanned);
                }
            }
            return result;
        }

        private static async Task ProcessAutoBackupAsync(ModServer server)
        {
            var metadata = server.Metadata;
            if (!metadata.AutoBackupEnabled) return;

            var now = DateTimeOffset.Now;
            var interval = TimeSpan.FromMinutes(Math.Max(1, metadata.AutoBackupIntervalMinutes));
            if (metadata.LastAutoBackupAt is null)
            {
                // 首次启用：从当前时刻起算，不立刻备份（避免打开开关就卡磁盘）。
                metadata.LastAutoBackupAt = now;
                server.Save();
                Changed?.Invoke();
                return;
            }
            if (now - metadata.LastAutoBackupAt.Value < interval) return;

            var running = ModServerRuntime.IsRunning(server);
            if (running)
            {
                try
                {
                    ModServerRuntime.SendCommand("save-off");
                    ModServerRuntime.SendCommand("save-all flush");
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "自动备份前暂停保存失败");
                }
                // 给服务端一点时间把区块写盘；再打包，降低备份里出现半写区块的概率。
                await Task.Delay(1500).ConfigureAwait(false);
            }

            try
            {
                if (!Directory.Exists(server.WorldPath))
                {
                    Logger.Warn($"自动备份跳过：世界目录不存在 {server.WorldPath}");
                    metadata.LastAutoBackupAt = DateTimeOffset.Now;
                    server.Save();
                    if (running) ModServerRuntime.PostSystemMessage("自动备份已跳过：世界目录不存在。");
                    Changed?.Invoke();
                    return;
                }

                var zip = await ServerBackups.CreateAsync(server.WorldPath, server.Path, "auto")
                    .ConfigureAwait(false);
                metadata.LastAutoBackupAt = DateTimeOffset.Now;
                server.Save();
                if (running) ModServerRuntime.PostSystemMessage($"自动备份完成：{Path.GetFileName(zip)}");
                Logger.Info($"服务器自动备份完成：{server.Name} → {zip}");
                Changed?.Invoke();
            }
            catch (Exception ex)
            {
                // 失败也推进时间戳，避免每 30 秒重复失败刷日志/卡磁盘；下一周期再试。
                metadata.LastAutoBackupAt = DateTimeOffset.Now;
                server.Save();
                Logger.Warn(ex, $"服务器自动备份失败：{server.Name}");
                if (running) ModServerRuntime.PostSystemMessage("自动备份失败：" + ex.Message);
                Changed?.Invoke();
            }
            finally
            {
                if (running)
                {
                    try { ModServerRuntime.SendCommand("save-on"); }
                    catch (Exception) { /* 进程已退出时忽略 */ }
                }
            }
        }

        private static async Task ProcessAutoRestartAsync(ModServer server)
        {
            var metadata = server.Metadata;
            if (!metadata.AutoRestartEnabled) return;
            if (!ModServerRuntime.IsRunning(server)) return;

            var now = DateTimeOffset.Now;
            var interval = TimeSpan.FromMinutes(Math.Max(1, metadata.AutoRestartIntervalMinutes));
            if (metadata.LastAutoRestartAt is null)
            {
                // 启动器启动服务器后开始计周期，保证启用时服务器未运行也能拿到完整间隔。
                metadata.LastAutoRestartAt = ModServerRuntime.StartedAt ?? now;
                server.Save();
                Changed?.Invoke();
                return;
            }
            if (now - metadata.LastAutoRestartAt.Value < interval) return;

            metadata.LastAutoRestartAt = now;
            server.Save();
            Changed?.Invoke();

            ModServerRuntime.PostSystemMessage("定时重启：服务器将在 5 秒后重启。");
            try
            {
                try { ModServerRuntime.SendCommand("say 服务器将在 5 秒后自动重启"); }
                catch (Exception) { /* 控制台不可用时仍继续重启流程 */ }
                await Task.Delay(5000).ConfigureAwait(false);
                await ModServerRuntime.StopAsync().ConfigureAwait(false);
                await Task.Delay(1500).ConfigureAwait(false);
                await ModServerRuntime.StartAsync(server, initializeOnly: false).ConfigureAwait(false);
                ModServerRuntime.PostSystemMessage("定时重启完成。");
                Logger.Info($"服务器定时重启完成：{server.Name}");
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, $"服务器定时重启失败：{server.Name}");
                ModServerRuntime.PostSystemMessage("定时重启失败：" + ex.Message);
            }
        }
    }
}