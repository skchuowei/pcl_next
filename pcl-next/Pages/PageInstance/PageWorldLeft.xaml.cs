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

        /// <summary>「文字翻译」右页实例（由本页统一缓存）。</summary>
        public static PageWorldTranslate FrmWorldTranslate = null;

        public FormMain.PageSubType PageID = FormMain.PageSubType.WorldTranslate;

        public PageWorldLeft()
        {
            InitializeComponent();
            this.ItemTranslate.Check += (p1, p2) => PageCheck((FrameworkElement)p1, (ModBase.RouteEventArgs)p2);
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
            this.ItemTranslate.Checked = true;
        }
    }
}
