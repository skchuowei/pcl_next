using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using MeloongCore;
using MeloongCore.Extensions;
using PCL.Download.Worlds;

namespace PCL
{
    /// <summary>版本设置 → 存档管理：列出当前实例 <c>saves</c> 下的存档，点击进入存档详情。</summary>
    public partial class PageInstanceWorld
    {
        public PageInstanceWorld()
        {
            InitializeComponent();
            this.BtnOpenSaves.Click += (_, __) => OpenSavesFolder();
            this.BtnRefresh.Click += (_, __) => RefreshAll();
            this.Loaded += (_, __) => RefreshAll();
        }

        /// <summary>当前实例的 saves 目录；实例为空时返回空字符串。</summary>
        public static string SavesDirectory
        {
            get
            {
                var instance = PageInstanceLeft.Instance;
                if (instance is null || string.IsNullOrWhiteSpace(instance.PathIndie))
                    return "";
                return Path.Combine(instance.PathIndie, "saves");
            }
        }

        /// <summary>刷新页面：实例信息与存档列表。</summary>
        public void RefreshAll()
        {
            if (!Dispatcher.CheckAccess())
            {
                ModBase.RunInUi(RefreshAll);
                return;
            }
            if (this.PanList is null)
                return;

            var instance = PageInstanceLeft.Instance;
            if (instance is null)
            {
                this.LabInstance.Text = "当前实例：未知";
                this.LabSavesRoot.Text = "存档目录：—";
                this.PanList.Children.Clear();
                this.LabEmpty.Visibility = Visibility.Visible;
                return;
            }

            string saves = SavesDirectory;
            this.LabInstance.Text = "当前实例：" + instance.Name;
            this.LabSavesRoot.Text = "存档目录：" + saves;

            try
            {
                var worlds = WorldCatalog.List(saves);
                this.PanList.Children.Clear();
                this.LabEmpty.Visibility = worlds.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                this.LabEmpty.Text = Directory.Exists(saves)
                    ? "这个实例还没有存档。"
                    : "这个实例还没有生成过 saves 文件夹，启动一次游戏后会自动创建。";
                foreach (var world in worlds)
                    this.PanList.Children.Add(BuildWorldItem(world));
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "刷新实例存档列表失败");
                ModMain.Hint("读取存档列表失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        private MyListItem BuildWorldItem(WorldSummary world)
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(world.VersionName))
                parts.Add("版本 " + world.VersionName);
            if (world.SizeBytes > 0)
                parts.Add(StringUtils.FormatByteSize(world.SizeBytes));
            if (world.LastPlayedLocal is { } lastPlayed)
                parts.Add("最后游玩 " + lastPlayed.ToString("yyyy-MM-dd HH:mm"));
            else if (world.DirectoryWriteTime != default)
                parts.Add("最后修改 " + world.DirectoryWriteTime.ToString("yyyy-MM-dd HH:mm"));
            if (!world.IsValid)
                parts.Add("level.dat 读取失败：" + (world.Error ?? "未知原因"));

            var item = new MyListItem
            {
                Title = world.DisplayName,
                Info = string.Join(" · ", parts),
                Logo = ModBase.Logo.IconButtonSave,
                LogoScale = 0.85d,
                IsScaleAnimationEnabled = false,
                // 必须显式设为 Clickable：MyListItem 默认是 None，而 None 在按下时直接返回，
                // 不会置 IsMouseDown，于是 Click 回调永远不会触发（表现为整行点不动）。
                Type = MyListItem.CheckType.Clickable,
                MinPaddingRight = 45,
                Tag = world
            };
            item.Click += (_, __) => OpenWorld(world);

            var open = new MyIconButton
            {
                Logo = ModBase.Logo.IconButtonOpen,
                LogoScale = 1.05d,
                Tag = world,
                ToolTip = "打开存档文件夹"
            };
            open.Click += (_, __) => OpenWorldFolder(world);
            item.Buttons = new[] { open };
            return item;
        }

        /// <summary>进入指定存档的详情页（文字翻译 / 备份还原 / 物品与实体清理）。</summary>
        public static void OpenWorld(WorldSummary world)
        {
            if (world is null)
                return;
            PageWorldLeft.World = world;
            ModMain.FrmWorldLeft?.ResetForWorld();
            ModMain.FrmMain.PageChange(
                new FormMain.PageStackData { Page = FormMain.PageType.InstanceWorld },
                FormMain.PageSubType.WorldTranslate);
        }

        private static void OpenWorldFolder(WorldSummary world)
        {
            if (world is null || !Directory.Exists(world.Directory))
            {
                ModMain.Hint("存档文件夹不存在，可能已被移动或删除。", ModMain.HintType.Red);
                return;
            }
            ModBase.OpenExplorer(world.Directory);
        }

        private void OpenSavesFolder()
        {
            string saves = SavesDirectory;
            if (string.IsNullOrWhiteSpace(saves))
                return;
            try
            {
                Directory.CreateDirectory(saves);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "创建 saves 目录失败");
                ModMain.Hint("无法创建存档文件夹：" + ex.Message, ModMain.HintType.Red);
                return;
            }
            ModBase.OpenExplorer(saves);
        }
    }
}
