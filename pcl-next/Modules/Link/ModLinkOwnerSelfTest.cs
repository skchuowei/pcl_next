using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using MeloongCore;

namespace PCL
{
    /// <summary>
    /// 联机模块「残留清理归属」自检（<c>--link-owner-test</c>，2026-11-27 事故回归用）。
    /// <para>
    /// 事故背景：同机两个启动器实例（本地建房 + 本地加入）时，旧实现按可执行文件路径清残留，
    /// 互相把对方的 easytier-core 杀掉，形成 4 秒一次互杀循环，加入侧连房主协议服务
    /// 10 秒后被 RST，界面报「你的网络环境不佳」。
    /// </para>
    /// <para>
    /// 本自检不起网络、不下载，只验判据本身：进程快照能不能读到父进程、启动器名识别对不对、
    /// 正在跑的 core 会被判成「有主（保护）」还是「残留（清理）」。
    /// </para>
    /// </summary>
    internal static class ModLinkOwnerSelfTest
    {
        public static void Run()
        {
            List<string> lines = new List<string>();
            lines.Add("联机模块残留清理归属自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            try
            {
                RunCore(lines);
            }
            catch (Exception ex)
            {
                lines.Add("[!] 自检未捕获异常：" + ex);
                Logger.Warn(ex, "[LinkOwnerTest] 自检异常");
            }
            finally
            {
                Write(lines);
            }
        }

        private static void RunCore(List<string> lines)
        {
            if (!OperatingSystem.IsWindows())
            {
                lines.Add("[0] 当前平台不是 Windows，跳过（Toolhelp32 判据只对 Windows 生效）");
                return;
            }

            int selfPid = Environment.ProcessId;
            string selfExe = Environment.ProcessPath ?? "";
            string selfName = string.IsNullOrEmpty(selfExe) ? "" : Path.GetFileName(selfExe);

            lines.Add($"[1] 自身：PID {selfPid}，可执行文件「{selfName}」，"
                      + $"识别为启动器={ModLinkEasyTier.IsLauncherProcessName(selfName)}（预期 True）");

            // 反例：联机模块自身与常见系统进程都不能被当成启动器，否则残留清理会失效
            lines.Add("[2] 反例：easytier-core.exe=" + ModLinkEasyTier.IsLauncherProcessName("easytier-core.exe")
                      + "，notepad.exe=" + ModLinkEasyTier.IsLauncherProcessName("notepad.exe")
                      + "（预期 False / False）");

            Dictionary<int, (int ParentId, string Name)> tree = ModLinkEasyTier.SnapshotProcessTree();
            lines.Add($"[3] 进程快照：{tree.Count} 项（预期 > 50，为 0 说明 Toolhelp32 结构体映射坏了）");

            bool selfFound = tree.TryGetValue(selfPid, out (int ParentId, string Name) selfEntry);
            if (!selfFound)
            {
                lines.Add("[4] 自身不在快照里 → 归属判定会退化为「全部当残留」，需要修结构体");
            }
            else
            {
                string parentName = tree.TryGetValue(selfEntry.ParentId, out (int ParentId, string Name) p) ? p.Name : "(已退出)";
                lines.Add($"[4] 自身父进程：PID {selfEntry.ParentId}「{parentName}」，"
                          + $"是否被当作「另一个活着的启动器」={ModLinkEasyTier.IsLauncherProcessName(parentName)}（预期 False）");
            }

            List<Process> cores = new List<Process>();
            try
            {
                cores.AddRange(Process.GetProcessesByName("easytier-core"));
            }
            catch (Exception ex)
            {
                lines.Add("[5] 枚举 easytier-core 失败：" + ex.Message);
            }
            lines.Add($"[5] 正在运行的 easytier-core：{cores.Count} 个");
            foreach (Process core in cores)
            {
                int parentId = 0;
                string parentName = "";
                if (tree.TryGetValue(core.Id, out (int ParentId, string Name) entry))
                {
                    parentId = entry.ParentId;
                    parentName = tree.TryGetValue(parentId, out (int ParentId, string Name) parent) ? parent.Name : "(已退出)";
                }
                bool protectedByOwner = parentId > 0 && parentId != selfPid
                                        && ModLinkEasyTier.IsLauncherProcessName(parentName);
                lines.Add($"    PID {core.Id}：父进程 {parentId}「{parentName}」→ "
                          + (protectedByOwner ? "有主，跳过清理" : "视为残留，会被清理"));
            }

            lines.Add($"[6] 判据结论：路径匹配已废弃，改为「父进程是活着的 PCL 启动器就跳过」；"
                      + $"同机多开时两侧 core 互不清理（本机 core 数 {cores.Count}）");
        }

        private static void Write(List<string> lines)
        {
            try
            {
                DirectoryUtils.Create(Paths.Base + @"PCL\");
                File.WriteAllText(Paths.Base + @"PCL\link-owner-test.txt",
                    string.Join("\r\n", lines), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[LinkOwnerTest] 报告写入失败");
            }
            foreach (string line in lines)
                Logger.Info("[LinkOwnerTest] " + line);
        }
    }
}
