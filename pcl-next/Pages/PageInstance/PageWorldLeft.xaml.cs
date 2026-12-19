using System;
using System.Windows;
using MeloongCore;
using PCL.Download.Worlds;

namespace PCL
{
    /// <summary>
    /// 单个存档的详情页左导航。目前只有「文字翻译」一项，后续存档功能在此追加。
    /// </summary>
    public partial class PageWorldLeft
    {
        /// <summary>当前正在查看的存档；由存档列表页在跳转前赋值。</summary>
        public static WorldSummary World = null;

        /// <summary>「文字翻译」「备份还原」「物品与实体清理」右页实例（由本页统一缓存）。</summary>
        public static PageWorldTranslate FrmWorldTranslate = null;
        public static PageWorldBackup FrmWorldBackup = null;
        public static PageWorldCleanup FrmWorldCleanup = null;

        /// <summary>当前存档的专属备份目录（位于实例 backups\worlds\&lt;存档文件夹名&gt;）。</summary>
        public static string BackupDirectory
        {
            get
            {
                var world = World;
                var instance = PageInstanceLeft.Instance;
                if (world is null || instance is null || string.IsNullOrWhiteSpace(instance.PathVersion))
                    return "";
                return WorldBackupService.GetBackupDirectory(instance.PathVersion, world.FolderName);
            }
        }

        public FormMain.PageSubType PageID = FormMain.PageSubType.WorldTranslate;

        public PageWorldLeft()
        {
            InitializeComponent();
            this.ItemTranslate.Check += (p1, p2) => PageCheck((FrameworkElement)p1, (ModBase.RouteEventArgs)p2);
            this.ItemBackup.Check += (p1, p2) => PageCheck((FrameworkElement)p1, (ModBase.RouteEventArgs)p2);
            this.ItemCleanup.Check += (p1, p2) => PageCheck((FrameworkElement)p1, (ModBase.RouteEventArgs)p2);
        }

        private void PageCheck(FrameworkElement sender, ModBase.RouteEventArgs e)
        {
            if (sender.Tag is not null)
                PageChange((FormMain.PageSubType)ModBase.Val(sender.Tag));
        }

        public object PageGet(FormMain.PageSubType ID = (FormMain.PageSubType)(-1))
        {
            if ((int)ID == -1)
                ID = PageID;
            switch (ID)
            {
                case FormMain.PageSubType.WorldTranslate:
                    {
                        if (FrmWorldTranslate is null)
                            FrmWorldTranslate = new PageWorldTranslate();
                        return FrmWorldTranslate;
                    }
                case FormMain.PageSubType.WorldBackup:
                    {
                        if (FrmWorldBackup is null)
                            FrmWorldBackup = new PageWorldBackup();
                        return FrmWorldBackup;
                    }
                case FormMain.PageSubType.WorldCleanup:
                    {
                        if (FrmWorldCleanup is null)
                            FrmWorldCleanup = new PageWorldCleanup();
                        return FrmWorldCleanup;
                    }
                default:
                    {
                        throw new Exception("未知的存档详情子页面种类：" + ((int)ID).ToString());
                    }
            }
        }

        public void PageChange(FormMain.PageSubType ID)
        {
            if (PageID == ID)
                return;
            ModAnimation.AniControlEnabled += 1;
            try
            {
                // 复用版本设置的右页切换动画，保证动画名与行为一致
                PageInstanceLeft.PageChangeRun((MyPageRight)PageGet(ID));
                PageID = ID;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"切换存档详情子页面失败（ID {ID}）");
            }
            finally
            {
                ModAnimation.AniControlEnabled -= 1;
            }
        }

        public void Refresh_Click(object sender, EventArgs e)
        {
            FrmWorldTranslate?.RefreshWorld();
            FrmWorldBackup?.RefreshWorld();
            FrmWorldCleanup?.RefreshWorld();
            this.ItemTranslate.Checked = true;
        }

        /// <summary>从存档列表进入某个存档时，复位左导航选中项并刷新已缓存的子页。</summary>
        public void ResetForWorld()
        {
            PageID = FormMain.PageSubType.WorldTranslate;
            this.ItemTranslate.Checked = true;
            FrmWorldTranslate?.RefreshWorld();
            FrmWorldBackup?.RefreshWorld();
            FrmWorldCleanup?.RefreshWorld();
        }
    }
}
