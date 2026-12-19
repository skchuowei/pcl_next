using System;
using System.Collections.Generic;

namespace PCL.Core.Link
{
    /// <summary>NextLink 支持的联机方式。</summary>
    public enum PclLinkMode
    {
        /// <summary>Next 大厅（pcl-next 自研大厅协议）。</summary>
        Next = 0,
        /// <summary>PCL2-CE 大厅。</summary>
        PclCe = 1,
        /// <summary>陶瓦（Terracotta）大厅。</summary>
        Terracotta = 2
    }

    /// <summary>联机方式的功能完成度。</summary>
    public enum PclLinkModeCompletion
    {
        /// <summary>尚未实现（规划中）。</summary>
        Planned = 0,
        /// <summary>部分实现，有限制。</summary>
        Partial = 1,
        /// <summary>核心链路已实现。</summary>
        Complete = 2
    }

    /// <summary>一种联机方式的静态说明（对外展示与选择用）。</summary>
    public sealed class PclLinkModeInfo
    {
        public PclLinkMode Mode { get; init; }
        /// <summary>命令行 / 配置里用的 id（next / ce / terracotta）。</summary>
        public string Id { get; init; } = "";
        public string Name { get; init; } = "";
        public string Summary { get; init; } = "";
        public PclLinkModeCompletion Completion { get; init; }
        /// <summary>完成度百分比（0-100）。</summary>
        public int Percent { get; init; }
        /// <summary>完成度中文标签：已完成 / 部分完成 / 未实现。</summary>
        public string CompletionLabel => PclLinkModes.Label(Completion);
        /// <summary>是否已经能实际使用（未实现的方式选中后会被拒绝）。</summary>
        public bool Implemented => Completion != PclLinkModeCompletion.Planned;
    }

    /// <summary>
    /// NextLink 联机方式目录：唯一真源，NextLink 命令行、配置、文档与本文件单测都从这里取。
    /// <para>
    /// 每种方式都带「功能完成度」标注，供 <c>nextlink modes</c> 与扩展说明原样展示。
    /// 未接入的方式（ce / terracotta）保留在目录里是为了让「可选方式 + 完成度」对外可见，
    /// 选中后会给出明确原因而不是静默按 Next 大厅去跑。
    /// </para>
    /// </summary>
    public static class PclLinkModes
    {
        public static readonly IReadOnlyList<PclLinkModeInfo> All = new[]
        {
            new PclLinkModeInfo
            {
                Mode = PclLinkMode.Next,
                Id = "next",
                Name = "Next 大厅",
                Completion = PclLinkModeCompletion.Complete,
                Percent = 100,
                Summary = "pcl-next 自研大厅协议：EasyTier 公共节点 + 大厅握手 + 准入网关；支持加入与创建，--direct 可作直连兜底。"
            },
            new PclLinkModeInfo
            {
                Mode = PclLinkMode.PclCe,
                Id = "ce",
                Name = "PCL2-CE 大厅",
                Completion = PclLinkModeCompletion.Planned,
                Percent = 0,
                Summary = "PCL2-CE 的 U/ 码与数字码大厅；邀请码解码与 Scaffolding 参数尚未移植进 NextLink。"
            },
            new PclLinkModeInfo
            {
                Mode = PclLinkMode.Terracotta,
                Id = "terracotta",
                Name = "陶瓦大厅",
                Completion = PclLinkModeCompletion.Planned,
                Percent = 0,
                Summary = "陶瓦（Terracotta）25 位 Base34 邀请码大厅；邀请码解码与参数尚未移植进 NextLink。"
            }
        };

        /// <summary>取一种联机方式的说明；未知值抛异常。</summary>
        public static PclLinkModeInfo Get(PclLinkMode mode)
        {
            foreach (PclLinkModeInfo info in All)
            {
                if (info.Mode == mode) return info;
            }
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "未知的联机方式");
        }

        /// <summary>按 id 或别名解析联机方式（不区分大小写）。</summary>
        public static bool TryParse(string? text, out PclLinkMode mode)
        {
            mode = PclLinkMode.Next;
            if (string.IsNullOrWhiteSpace(text)) return false;
            switch (text.Trim().ToLowerInvariant())
            {
                case "next":
                case "pclnext":
                case "pcl-next":
                case "next大厅":
                    mode = PclLinkMode.Next;
                    return true;
                case "ce":
                case "pclce":
                case "pcl2-ce":
                case "pclce-scaffold":
                    mode = PclLinkMode.PclCe;
                    return true;
                case "terracotta":
                case "陶瓦":
                case "陶瓦大厅":
                    mode = PclLinkMode.Terracotta;
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>完成度中文标签。</summary>
        public static string Label(PclLinkModeCompletion completion) => completion switch
        {
            PclLinkModeCompletion.Complete => "已完成",
            PclLinkModeCompletion.Partial => "部分完成",
            _ => "未实现"
        };
    }
}