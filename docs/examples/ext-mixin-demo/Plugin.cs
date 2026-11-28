using System;
using System.IO;
using HarmonyLib;

namespace DemoMixin
{
    /// <summary>
    /// 示例代码级扩展（L1）。
    ///
    /// 用字符串定位目标类型，而不是 typeof(PCL.ModMain)：
    /// 这样插件工程不需要引用宿主程序集，宿主升级后也不会因为强类型引用而加载失败。
    /// </summary>
    [HarmonyPatch("PCL.ModMain", "Hint")]
    internal static class PatchHint
    {
        private static void Postfix()
        {
            Probe.Write("Hint 被调用：补丁已生效");
        }
    }

    internal static class Probe
    {
        /// <summary>写到启动器目录下的 PCL\DemoMixin.log，便于肉眼确认补丁真的跑起来了。</summary>
        internal static void Write(string what)
        {
            try
            {
                string pclDir = Path.Combine(AppContext.BaseDirectory, "PCL");
                Directory.CreateDirectory(pclDir);
                File.AppendAllText(Path.Combine(pclDir, "DemoMixin.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + "  " + what + Environment.NewLine);
            }
            catch
            {
                // 示例插件：写日志失败不影响启动器
            }
        }
    }
}
