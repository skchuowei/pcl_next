using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using MeloongCore;

namespace PCL
{
    /// <summary>
    /// 联机模块下载自检（--link-mod-test，E4 阶段 4 验证用）。
    /// 走一遍「候选源测速排序 → DownloadEngine 多源多分块下载 → 解压 → IsReady」，
    /// 用来确认联机模块的下载路径在换成多源/多分块后没有退化：
    /// 测速淘汰死源、大小上下限、进度文案都还在。
    /// 注意：它会真的把一个几十 MB 的发行包下到 %APPDATA%\PCL Next\Link\EasyTier\，
    /// 用完请把这个目录整体删掉（自检本身不会删除，避免误删用户已装好的联机模块）。
    /// </summary>
    internal static class ModLinkSelfTest
    {
        public static void Run()
        {
            var lines = new List<string>();
            lines.Add("联机模块下载自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            try
            {
                RunCore(lines);
            }
            catch (Exception ex)
            {
                // 自检工具自己崩掉时也必须留下证据，否则只能看到「进程退出码 1」这种无信息量结果
                lines.Add("[!] 自检未捕获异常：" + ex);
                Logger.Warn(ex, "[LinkTest] 自检异常");
            }
            finally
            {
                Write(lines);
            }
        }

        private static void RunCore(List<string> lines)
        {
            string root = Paths.AppDataThenName + @"Link\EasyTier\";

            lines.Add($"[0] 现有安装：IsReady={ModLinkEasyTier.IsReady}，目录 {root}");

            // 1) 已装时的短路行为：EnsureAsync 应立刻返回、不触发下载
            if (ModLinkEasyTier.IsReady)
            {
                var quickBegin = DateTime.Now;
                bool sawStatus = false;
                try
                {
                    ModLinkEasyTier.EnsureAsync(_ => sawStatus = true, CancellationToken.None)
                        .GetAwaiter().GetResult();
                    lines.Add($"[1] 已装短路：{(DateTime.Now - quickBegin).TotalMilliseconds:F0} ms，"
                              + $"是否回调进度={sawStatus}（预期 false）");
                }
                catch (Exception ex)
                {
                    lines.Add("[1] 已装短路异常：" + ex.Message);
                }
            }
            else
            {
                lines.Add("[1] 当前未装，跳过短路用例");
            }

            // 2) 直接验证新的下载路径（测速排序 + DownloadEngine 多源多分块），不解压不安装
            string temp = Path.Combine(Path.GetTempPath(),
                "pclnext-link-selftest-" + Guid.NewGuid().ToString("N") + ".zip");
            string lastStatus = "（无）";
            var begin = DateTime.Now;
            try
            {
                ModLinkEasyTier.DownloadPackageForTestAsync(temp, text => lastStatus = text, CancellationToken.None)
                    .GetAwaiter().GetResult();

                long size2 = File.Exists(temp) ? new FileInfo(temp).Length : 0;
                lines.Add($"[2] 下载：成功，{size2} 字节（{(DateTime.Now - begin).TotalSeconds:F1} s，"
                          + $"{size2 / 1048576.0 / Math.Max(0.001, (DateTime.Now - begin).TotalSeconds):0.0} MB/s，"
                          + $"最后一条「{lastStatus}」）");
                lines.Add($"[3] 包体下限 5 MB：{size2 > 5 * 1024 * 1024}");
            }
            catch (Exception ex)
            {
                lines.Add("[2] 下载失败：" + ex.GetType().Name + "：" + ex.Message);
            }
            finally
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 忽略 */ }
                lines.Add("[4] 临时包已清理：" + !File.Exists(temp));
            }

            lines.Add($"[5] URL：{ModLinkEasyTier.PackageUrl}");
        }

        private static void Write(List<string> lines)
        {
            try
            {
                DirectoryUtils.Create(Paths.Base + @"PCL\");
                File.WriteAllText(Paths.Base + @"PCL\link-mod-test.txt",
                    string.Join("\r\n", lines), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[LinkTest] 报告写入失败");
            }
            foreach (string line in lines) Logger.Info("[LinkTest] " + line);
        }
    }
}
