using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using MeloongCore;

namespace PCL
{
    /// <summary>
    /// 内存优化引擎，对标原版 PCL 百宝箱的内存优化功能。
    /// 通过 NtSetSystemInformation 清理进程工作集、文件缓存、已修改列表与待机列表，
    /// 降低系统物理内存占用（不仅限于 Minecraft）。
    /// </summary>
    internal static class ModMemoryOptimize
    {

        #region 本地声明

        /// <summary>
        /// SystemMemoryListInformation：输入为 SYSTEM_MEMORY_LIST_COMMAND 的内存列表命令。
        /// </summary>
        private const int SystemMemoryListInformation = 80;
        private const int SystemFileCacheInformationEx = 81;
        private const int SystemCombinePhysicalMemoryInformation = 130;
        private const int SystemRegistryReconciliationInformation = 155;

        /// <summary>
        /// 内存列表命令所需特权（RtlAdjustPrivilege 的特权编号）。
        /// </summary>
        private const uint SeIncreaseQuotaPrivilege = 5;
        private const uint SeProfileSingleProcessPrivilege = 13;

        [DllImport("ntdll.dll")]
        private static extern uint NtSetSystemInformation(int InfoClass, IntPtr Info, uint Length);

        [DllImport("ntdll.dll")]
        private static extern uint RtlAdjustPrivilege(uint Privilege, byte Enable, byte CurrentThread, out byte WasEnabled);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetProcessWorkingSetSize(IntPtr Process, IntPtr Minimum, IntPtr Maximum);

        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_FILECACHE_INFORMATION
        {
            public UIntPtr CurrentSize;
            public UIntPtr PeakSize;
            public UIntPtr PageFaultCount;
            public UIntPtr MinimumWorkingSet;
            public UIntPtr MaximumWorkingSet;
            public UIntPtr CurrentSizeIncludingTransitionInPages;
            public UIntPtr PeakSizeIncludingTransitionInPages;
            public UIntPtr TransitionRePurposeCount;
            public UIntPtr Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORY_COMBINE_INFORMATION_EX
        {
            public IntPtr Handle;
            public UIntPtr PagesCombined;
            public uint Flags;
        }

        private static int RunningState;

        #endregion

        #region 入口

        /// <summary>
        /// 用户入口。非管理员时经 UAC 提权到 --memory 子进程执行，管理员时直接执行。
        /// 可从任意线程调用；ShowHint 为 false 时全程静默（仅记日志）。
        /// </summary>
        public static void Optimize(bool ShowHint)
        {
            if (Interlocked.CompareExchange(ref RunningState, 1, 0) != 0)
            {
                if (ShowHint)
                    ModMain.Hint("内存优化尚未结束，请稍等！");
                return;
            }
            try
            {
                if (ShowHint)
                    ModMain.Hint("正在进行内存优化……");
                if (WindowsUtils.HasAdminRole())
                {
                    OptimizeInternal(ShowHint);
                    return;
                }
                int FreedKb;
                try
                {
                    // 提权子进程执行 --memory，退出码即释放的内存（K）
                    FreedKb = ModBase.RunAsAdmin("--memory");
                }
                catch (Exception ex)
                {
                    if (ex is Win32Exception { NativeErrorCode: 1223 })
                    {
                        Logger.Info("[内存优化] 已取消 UAC 授权");
                        if (ShowHint)
                            ModMain.Hint("已取消授权，内存优化未执行。");
                    }
                    else
                    {
                        Logger.Warn(ex, "[内存优化] 提权进程启动失败");
                        if (ShowHint)
                            ModMain.Hint("内存优化失败：提权进程启动失败，请允许管理员权限以使用内存优化。", ModMain.HintType.Red);
                    }
                    return;
                }
                if (FreedKb < 0)
                {
                    // 子进程失败时已自行弹窗说明原因
                    Logger.Warn($"[内存优化] 提权子进程执行失败（返回值 {FreedKb}）");
                    if (ShowHint)
                        ModMain.Hint("内存优化失败，请查看弹窗详情。", ModMain.HintType.Red);
                    return;
                }
                if (ShowHint)
                    ShowResult(FreedKb * 1024L);
            }
            finally
            {
                Interlocked.Exchange(ref RunningState, 0);
            }
        }

        /// <summary>
        /// 操作本体：执行全部内存清理操作（供 --memory 提权子进程与管理员直接调用）。
        /// 仅当全部操作失败时抛出异常，供 --memory 形成 -1 退出码。
        /// </summary>
        public static void OptimizeInternal(bool ShowHint)
        {
            ulong Before = My.Computer.Info.AvailablePhysicalMemory;
            Logger.Info($"[内存优化] 开始，可用内存 {StringUtils.FormatByteSize((long)Before)}");
            AcquirePrivileges();
            ReleaseSelfMemory();
            int Failed = 0;
            Failed += RunStep("清空进程工作集", () => ExecuteMemoryListOperation(2));
            Failed += RunStep("刷新文件缓存", FlushFileCache);
            Failed += RunStep("刷新已修改列表", () => ExecuteMemoryListOperation(3));
            Failed += RunStep("清空待机列表", () => ExecuteMemoryListOperation(4));
            Failed += RunStep("清空低优先级待机列表", () => ExecuteMemoryListOperation(5));
            Failed += RunStep("合并注册表事务", RegistryReconciliation);
            Failed += RunStep("合并物理内存页", CombinePhysicalMemory);
            if (Failed >= 7)
                throw new Exception("所有内存优化操作均被系统拒绝，可能缺少管理员权限。");
            long Freed = 0L;
            ulong After = My.Computer.Info.AvailablePhysicalMemory;
            if (After > Before)
                Freed = (long)(After - Before);
            Logger.Info($"[内存优化] 完成，共释放 {StringUtils.FormatByteSize(Freed)}，目前可用内存 {StringUtils.FormatByteSize((long)After)}");
            if (ShowHint)
                ShowResult(Freed);
        }

        #endregion

        #region 优化实现

        /// <summary>
        /// 启用内存列表命令所需的特权。失败不致命（部分操作在无特权时仍可执行）。
        /// </summary>
        private static void AcquirePrivileges()
        {
            TryPrivilege(SeIncreaseQuotaPrivilege);
            TryPrivilege(SeProfileSingleProcessPrivilege);
        }

        private static void TryPrivilege(uint Privilege)
        {
            try
            {
                uint Status = RtlAdjustPrivilege(Privilege, 1, 0, out _);
                if (Status != 0)
                    Logger.Warn($"[内存优化] 启用特权 {Privilege} 失败（NTSTATUS 0x{Status:X8}）");
                else
                    Logger.Info($"[内存优化] 已启用特权 {Privilege}");
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, $"[内存优化] 启用特权 {Privilege} 时出现异常");
            }
        }

        /// <summary>
        /// 回收自身内存：完整 GC 后将自身工作集压缩到最小。
        /// </summary>
        private static void ReleaseSelfMemory()
        {
            try
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[内存优化] 自身内存回收失败");
            }
        }

        /// <summary>
        /// 执行单个优化步骤。返回 1 表示失败（已记日志），0 表示成功。
        /// </summary>
        private static int RunStep(string Name, Action Operation)
        {
            try
            {
                Operation();
                Logger.Info($"[内存优化] {Name}：成功");
                return 0;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, $"[内存优化] {Name}：失败");
                return 1;
            }
        }

        /// <summary>
        /// 提交内存列表命令（SYSTEM_MEMORY_LIST_COMMAND）：
        /// 2 清空进程工作集、3 刷新已修改列表、4 清空待机列表、5 清空低优先级待机列表。
        /// </summary>
        private static void ExecuteMemoryListOperation(int Command)
        {
            IntPtr Buffer = Marshal.AllocHGlobal(sizeof(int));
            try
            {
                Marshal.WriteInt32(Buffer, Command);
                uint Status = NtSetSystemInformation(SystemMemoryListInformation, Buffer, sizeof(int));
                if (Status != 0)
                    throw new Exception($"NTSTATUS 0x{Status:X8}");
            }
            finally
            {
                Marshal.FreeHGlobal(Buffer);
            }
        }

        /// <summary>
        /// 刷新系统文件缓存：将缓存工作集上下限设为 (SIZE_T)-1 以触发收缩（清空系统缓存工作集）。
        /// </summary>
        private static void FlushFileCache()
        {
            var Info = new SYSTEM_FILECACHE_INFORMATION
            {
                MinimumWorkingSet = UIntPtr.MaxValue,
                MaximumWorkingSet = UIntPtr.MaxValue
            };
            ExecuteStructureOperation(Info, SystemFileCacheInformationEx);
        }

        /// <summary>
        /// 合并注册表事务（无需特权）。
        /// </summary>
        private static void RegistryReconciliation()
        {
            uint Status = NtSetSystemInformation(SystemRegistryReconciliationInformation, IntPtr.Zero, 0);
            if (Status != 0)
                throw new Exception($"NTSTATUS 0x{Status:X8}");
        }

        /// <summary>
        /// 合并物理内存页（内存去重）。
        /// </summary>
        private static void CombinePhysicalMemory()
        {
            ExecuteStructureOperation(new MEMORY_COMBINE_INFORMATION_EX(), SystemCombinePhysicalMemoryInformation);
        }

        private static void ExecuteStructureOperation<T>(T Structure, int InfoClass) where T : struct
        {
            int Size = Marshal.SizeOf<T>();
            IntPtr Buffer = Marshal.AllocHGlobal(Size);
            try
            {
                Marshal.StructureToPtr(Structure, Buffer, false);
                uint Status = NtSetSystemInformation(InfoClass, Buffer, (uint)Size);
                if (Status != 0)
                    throw new Exception($"NTSTATUS 0x{Status:X8}");
            }
            finally
            {
                Marshal.FreeHGlobal(Buffer);
            }
        }

        /// <summary>
        /// 提示优化结果。FreedBytes 为优化前后可用物理内存之差（已钳制为非负）。
        /// </summary>
        private static void ShowResult(long FreedBytes)
        {
            ulong After = My.Computer.Info.AvailablePhysicalMemory;
            ModMain.Hint($"内存优化结束，共优化 {StringUtils.FormatByteSize(FreedBytes)}，目前可用内存 {StringUtils.FormatByteSize((long)After)}", ModMain.HintType.Green);
        }

        #endregion

    }
}
