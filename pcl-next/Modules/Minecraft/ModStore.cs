using System;
using System.IO;
using System.Text;
using MeloongCore;

namespace PCL
{
    /// <summary>
    /// 游戏文件夹结构与实例内容库（PCL Store）的实验性入口。
    /// 本阶段只负责结构定义、目录解析与 store 目录骨架，<b>不做任何既有文件的迁移、移动或改写</b>。
    /// 结构值：0 = 默认官方结构（关闭文件隔离）；1 = 普通目录（开启文件隔离）；2 = Next-0.1 结构。
    /// </summary>
    public static class ModStore
    {
        public const int StructureOfficial = 0;
        public const int StructureIndie = 1;
        public const int StructureNext = 2;

        public const string StoreFolderName = "store";
        public const string StructureMarkerName = "structure.json";
        public const string StructureVersion = "next-0.1";

        /// <summary>
        /// 调试开关：实例内容库（store）。开发版默认开启，其余渠道默认关闭。
        /// </summary>
        public static bool DebugStoreEnabled => Settings.Get<bool>("SystemDebugStore");

        /// <summary>
        /// 调试开关：启动参数编排（argfile / 参数来源分解）。本阶段尚无消费方，仅登记开关。
        /// </summary>
        public static bool DebugLaunchComposeEnabled => Settings.Get<bool>("SystemDebugLaunchCompose");

        /// <summary>
        /// 调试开关：AppCDS 类共享加速。本阶段尚无消费方，仅登记开关。
        /// </summary>
        public static bool DebugAppCdsEnabled => Settings.Get<bool>("SystemDebugAppCds");

        /// <summary>
        /// 调试开关：启动耗时记录。本阶段尚无消费方，仅登记开关。
        /// </summary>
        public static bool DebugTimelineEnabled => Settings.Get<bool>("SystemDebugTimeline");

        /// <summary>
        /// 弹窗中的选项标题（保持简短，避免在 400px 宽的选择弹窗中被省略）。
        /// </summary>
        public static string GetStructureTitle(int structure)
        {
            switch (structure)
            {
                case StructureOfficial:
                    return "默认官方结构（不隔离）";
                case StructureIndie:
                    return "普通目录（隔离）";
                case StructureNext:
                    return "Next-0.1 结构（隔离 + 内容库）";
                default:
                    return "未知结构";
            }
        }

        /// <summary>
        /// 结构按钮上显示的当前值。
        /// </summary>
        public static string GetStructureButtonText(int structure)
        {
            switch (structure)
            {
                case StructureOfficial:
                    return "默认官方结构（不隔离）";
                case StructureIndie:
                    return "普通目录（隔离）";
                case StructureNext:
                    return "Next-0.1 结构（隔离 + 内容库）";
                default:
                    return "跟随当前自动判定";
            }
        }

        /// <summary>
        /// 每个结构的完整说明，用于弹窗内悬停提示与二次确认文案。
        /// </summary>
        public static string GetStructureTooltip(int structure)
        {
            switch (structure)
            {
                case StructureOfficial:
                    return "关闭文件隔离：所有版本共用同一个 mods、saves 等目录，与原版启动器行为一致。" + Environment.NewLine
                        + "适合只玩原版、不需要多版本共存的场景。";
                case StructureIndie:
                    return "开启文件隔离：每个版本的 mods、saves、config 等文件独立存放在各自的版本文件夹中，互不干涉。" + Environment.NewLine
                        + "这是 PCL 长期以来的常见用法，适合多版本、多整合包共存。";
                case StructureNext:
                    return "在普通目录（文件隔离）的基础上启用实例内容库 store：跨实例的重复只读文件只保留一份实体，其余位置通过硬链接复用；" + Environment.NewLine
                        + "同时为启动参数编排、classpath 缓存、AppCDS 预留结构。实验功能，可能出现游戏文件缺失等问题。" + Environment.NewLine
                        + "切换本结构不会移动、删除任何既有文件，只改变启动器查找目录的方式。";
                default:
                    return "";
            }
        }

        /// <summary>
        /// 某个游戏根目录下的 store 目录（以 \ 结尾）。
        /// </summary>
        public static string GetStoreFolder(string mcFolder)
        {
            return Path.Combine(mcFolder, StoreFolderName) + @"\";
        }

        /// <summary>
        /// store 目录骨架是否已经建立。
        /// </summary>
        public static bool IsSkeletonReady(string mcFolder)
        {
            try
            {
                return File.Exists(Path.Combine(GetStoreFolder(mcFolder), StructureMarkerName));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "检查 store 结构标记失败");
                return false;
            }
        }

        /// <summary>
        /// 建立 store 目录骨架。只新增空目录与一个结构标记文件，不触碰任何既有游戏文件。
        /// </summary>
        public static bool EnsureSkeleton(string mcFolder, out string error)
        {
            error = null;
            try
            {
                if (string.IsNullOrWhiteSpace(mcFolder))
                {
                    error = "游戏文件夹路径为空";
                    return false;
                }
                string Root = GetStoreFolder(mcFolder);
                foreach (string Sub in new[] { "objects", "index", "refs", "cache", "tmp", "trash" })
                    Directory.CreateDirectory(Path.Combine(Root, Sub));

                string Marker = Path.Combine(Root, StructureMarkerName);
                if (!File.Exists(Marker))
                {
                    var Json = new StringBuilder();
                    Json.AppendLine("{");
                    Json.AppendLine($"  \"structure\": \"{StructureVersion}\",");
                    Json.AppendLine($"  \"created\": \"{DateTime.Now:yyyy-MM-dd HH:mm:ss}\",");
                    Json.AppendLine("  \"note\": \"由 PCL Next 创建的结构标记；删除本文件不会影响游戏，只影响启动器对内容库的识别。\"");
                    Json.AppendLine("}");
                    File.WriteAllText(Marker, Json.ToString(), Encoding.UTF8);
                }
                Logger.Info($"已建立 Next-0.1 结构骨架：{Root}");
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Logger.Warn(ex, $"建立 Next-0.1 结构骨架失败：{mcFolder}");
                return false;
            }
        }
    }
}
