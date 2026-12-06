using MeloongCore;

namespace PCL
{
    /// <summary>
    /// 服务器管理模式左侧导航。布局与下载页 PageDownloadLeft 一致：
    /// 顶部一行分组标题（服务器名称）+ 图标列表，选中项由左侧竖条和前景色标识。
    /// 运行状态、路径、目录按钮都移到右侧内容页，左侧只负责导航。
    /// </summary>
    public partial class PageServerLeft
    {
        private bool _syncingNav;

        public PageServerLeft()
        {
            InitializeComponent();

            NavStart.Check += (_, _) => SelectTab(0);
            NavWorld.Check += (_, _) => SelectTab(1);
            NavUptime.Check += (_, _) => SelectTab(2);
            NavSettings.Check += (_, _) => SelectTab(3);
            NavPlugins.Check += (_, _) => SelectTab(4);
            NavLog.Check += (_, _) => SelectTab(5);
            _syncingNav = true;
            NavStart.Checked = true;
            _syncingNav = false;

            ItemBack.Click += (_, _) =>
            {
                ModServerRegistry.ExitManagement();
                ModServerRegistry.BrowsingRoot = null;
                ModMain.FrmMain.PageChange(FormMain.PageType.InstanceSelect);
            };
            Loaded += (_, _) => Refresh();
            ModServerRuntime.StateChanged += () => ModBase.RunInUi(Refresh);
        }

        private void SelectTab(int index)
        {
            if (_syncingNav) return;
            ModMain.FrmServerRight?.SelectTab(index);
        }

        /// <summary>
        /// 由右侧内容页反向同步选中项（例如从服务器卡片的「设置」按钮直接打开设置页）。
        /// </summary>
        public void SyncTab(int index)
        {
            _syncingNav = true;
            switch (index)
            {
                case 1: NavWorld.Checked = true; break;
                case 2: NavUptime.Checked = true; break;
                case 3: NavSettings.Checked = true; break;
                case 4: NavPlugins.Checked = true; break;
                case 5: NavLog.Checked = true; break;
                default: NavStart.Checked = true; break;
            }
            _syncingNav = false;
        }

        public void Refresh()
        {
            var server = ModServerRegistry.Selected;
            LabName.Text = server is null ? "未选择服务器" : server.Name;
        }
    }
}
