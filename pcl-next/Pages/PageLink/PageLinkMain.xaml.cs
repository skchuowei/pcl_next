using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MeloongCore;
using MeloongCore.Extensions;
using MeloongCore.Wpf;

namespace PCL
{

    /// <summary>
    /// 联机页面（pcl-next 自研重写版）。
    /// <para>
    /// 与上游旧联机页的区别：不再依赖「下载联机模块」加载器链路，也不再读
    /// <c>ModSecret.ServerConfig</c>；所有联机逻辑收敛到 <see cref="ModLinkSession"/>。
    /// 界面为「左侧导航 + 右侧面板」双栏布局，导航项与设置页左栏共用同款 MyListItem。
    /// </para>
    /// </summary>
    public partial class PageLinkMain
    {

        private static string _lastCode = "";

        /// <summary>房主侧正在运行的只读共享服务；同一时刻只保留一个，重复点击会先停掉旧的。</summary>
        private static ModLinkTransfer.Server _syncServer;

        /// <summary>上一次刷新时看到的联机会话角色，用于判断是否需要自动切面板。</summary>
        private ModLinkSession.Role _lastRole = ModLinkSession.Role.None;

        private static readonly SolidColorBrush BrushOk = new SolidColorBrush(Color.FromRgb(0x35, 0xA1, 0x73));
        private static readonly SolidColorBrush BrushFail = new SolidColorBrush(Color.FromRgb(0xE0, 0x5A, 0x5A));
        private static readonly SolidColorBrush BrushBusy = new SolidColorBrush(Color.FromRgb(0x2E, 0x7C, 0xD7));
        private static readonly SolidColorBrush BrushIdle = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));

        public PageLinkMain()
        {
            InitializeComponent();
            this.ItemLink.Check += (p1, p2) => NavCheck((MyListItem)p1);
            this.ItemSettings.Check += (p1, p2) => NavCheck((MyListItem)p1);
            this.TabCreate.Check += (p1, p2) => TabCheck((MyRadioButton)p1);
            this.TabJoin.Check += (p1, p2) => TabCheck((MyRadioButton)p1);
            this.TabCreate.SetChecked(true, false, false);
            this.BtnBackLobby.Click += (_, __) => NavLobby();
            this.BtnResetLink.Click += (_, __) => ResetLinkSettings();
            this.CheckLatency.Change += (_, __) => SaveLinkSettings();
            this.CheckPunch.Change += (_, __) => SaveLinkSettings();
            this.CheckIPv6.Change += (_, __) => SaveLinkSettings();
            this.CheckSecure.Change += (_, __) => SaveLinkSettings();
            this.CheckShareGame.Change += (_, __) => SaveLinkSettings();
            this.CheckCliOutput.Change += (_, __) => SaveLinkSettings();
        this.CheckAutoPort.Change += (_, __) => SaveLinkSettings();
        this.CheckAutoPack.Change += (_, __) => SaveLinkSettings();
        this.CheckReportState.Change += (_, __) => SaveLinkSettings();
        this.CheckShowEntry.Change += (_, __) => SaveLinkSettings();
        this.TextPortStart.LostFocus += (_, __) => SavePortStart();
            this.ComboProtocol.SelectionChanged += (_, __) => SaveLinkSettings();
            this.ComboInterop.SelectionChanged += (_, __) => SaveLinkSettings();
            this.TextNick.LostFocus += (_, __) => SaveLinkSettings();
            this.TextCustomPeer.LostFocus += (_, __) => SaveLinkSettings();
            this.BtnCreate.Click += (_, __) => CreateRoom();
            this.BtnCheckPort.Click += (_, __) => CheckPort();
            this.BtnSyncExport.Click += (_, __) => ExportSyncManifest();
            this.BtnSyncCompare.Click += (_, __) => CompareSyncManifest();
            this.BtnSyncShare.Click += (_, __) => ShareSyncResources();
            this.BtnSyncPull.Click += (_, __) => PullSyncFiles();
            this.BtnJoin.Click += (_, __) => JoinFromInput();
            this.BtnLeave.Click += (_, __) => ModLinkSession.Leave();
            this.BtnCopyRoomCode.Click += (_, __) => CopyText(ModLinkSession.InviteCode, "邀请码");
            this.BtnCopyHostId.Click += (_, __) => CopyText(ModLinkSession.HostMachineId, "房主 ID");
            this.BtnCopyRoomAddress.Click += (_, __) =>
                CopyText(ModLinkSession.LocalJoinPort > 0 ? "127.0.0.1:" + ModLinkSession.LocalJoinPort : "", "游戏内地址");
            this.BtnClear.Click += (_, __) => this.TextJoinCode.Text = "";
            this.BtnPaste.Click += (_, __) => PasteCode();
            this.LinkEasyTier.MouseLeftButtonUp += (_, __) => OpenLink("https://easytier.cn");
            this.LinkDocs.MouseLeftButtonUp += (_, __) => OpenLink("https://easytier.cn/guide/network/quick-networking.html");
            this.TextJoinCode.KeyDown += (_, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter)
                    JoinFromInput();
            };
            this.TextHostPort.KeyDown += (_, e) =>
            {
                if (e.Key != System.Windows.Input.Key.Enter)
                    return;
                // 已在房间里：这个输入框变成「手动指定端口」的兜底入口
                if (ModLinkSession.IsHost && ModLinkSession.IsActive)
                {
                    if (int.TryParse((this.TextHostPort.Text ?? "").Trim(), out int manual) && manual > 0 && manual <= 65535)
                        ModLinkRuntime.SetManualPort(manual);
                    else
                        ModMain.Hint("请填 1-65535 之间的端口，或清空改用自动识别", ModMain.HintType.Red);
                    return;
                }
                CreateRoom();
            };
            ModLinkSession.Changed += RefreshUi;
            ModLinkRuntime.Changed += RefreshUi;
            _durationTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _durationTimer.Tick += (_, __) => RefreshDuration();
            this.Loaded += (_, __) =>
            {
                LoadLinkSettings();
                RefreshUi();
                _durationTimer.Start();
            };
            this.Unloaded += (_, __) =>
            {
                _durationTimer?.Stop();
                ModLinkSession.Changed -= RefreshUi;
                ModLinkRuntime.Changed -= RefreshUi;
            };
        }

        #region 对外入口

        /// <summary>弹出输入框让用户填邀请码并加入（供剪贴板 / 协议唤起调用）。</summary>
        public static void Join()
        {
            string code = ModMain.MyMsgBoxInput(
                "输入邀请码",
                "输入房主发给你的邀请码。",
                HintText: string.IsNullOrEmpty(_lastCode) ? "" : "使用上一次的邀请码");
            if (string.IsNullOrEmpty(code) && !string.IsNullOrEmpty(_lastCode))
                code = _lastCode;
            if (code is null)
                return;
            Join(code);
        }

        /// <summary>直接用给定邀请码加入大厅。</summary>
        public static void Join(string code)
        {
            if (string.IsNullOrWhiteSpace(code))
                return;
            if (ModMain.FrmLinkMain is null)
            {
                ModMain.FrmMain?.PageChange((FormMain.PageStackData)FormMain.PageType.Link, FormMain.PageSubType.LinkMain);
                if (ModMain.FrmLinkMain is null)
                {
                    ModMain.Hint("请先打开联机页面", ModMain.HintType.Red);
                    return;
                }
            }
            ModMain.FrmLinkMain.JoinInternal(code);
        }

        /// <summary>
        /// 退出程序前处理联机。返回 true 表示不要关闭程序。
        /// </summary>
        public bool TryExit(bool force, bool askUser)
        {
            if (!ModLinkSession.IsActive)
                return false;
            if (!force && askUser)
            {
                if (ModMain.MyMsgBox("联机仍在进行中，是否退出房间并关闭启动器？", "退出联机", "退出房间", "取消") == 2)
                    return true;
            }
            ModLinkSession.Leave();
            return false;
        }

        #endregion

        #region 导航与面板切换

        /// <summary>面板切换动画的分组名，连续点击时用它终止上一轮动画。</summary>
        private const string PanelAniName = "PageLinkMain PanelChange";

        /// <summary>面板总数（0 联机 / 1 设置）。</summary>
        private const int PanelCount = 2;

        /// <summary>当前显示的面板序号。</summary>
        private int _shownPanel = 0;

        /// <summary>联机面板内的选项卡序号（0 创建 / 1 加入）。</summary>
        private int _shownTab = 0;

        /// <summary>联机时长刷新的定时器（只在大厅/房间中走动）。</summary>
        private System.Windows.Threading.DispatcherTimer _durationTimer;

        // 防重入：SetChecked(true) 对已选中项也会无条件重发 Check 事件，
        // 若在 Check 回调里再次同步选中态会形成自激递归，导致界面卡死。
        private bool _updatingPanel;
        private bool _updatingTab;

        private void NavCheck(MyListItem sender)
        {
            if (_updatingPanel)
                return;
            if (sender.Tag is null)
                return;
            ShowPanel((int)ModBase.Val(sender.Tag));
        }

        private void TabCheck(MyRadioButton sender)
        {
            if (_updatingTab)
                return;
            ShowTab(sender == this.TabJoin ? 1 : 0);
        }

        /// <summary>按序号取左侧导航项。</summary>
        private MyListItem ItemAt(int index)
        {
            return index switch
            {
                0 => this.ItemLink,
                1 => this.ItemSettings,
                _ => null
            };
        }

        /// <summary>按序号取右侧面板。</summary>
        private FrameworkElement PaneAt(int index)
        {
            return index switch
            {
                0 => this.PanLink,
                1 => this.PanSettings,
                _ => null
            };
        }

        /// <summary>切换联机面板内的选项卡（只在未进房时可见）。</summary>
        private void ShowTab(int index)
        {
            if (_shownTab == index)
                return;
            _shownTab = index;
            this.PanCreate.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
            this.PanJoin.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
            if (!_updatingTab)
            {
                MyRadioButton tab = index == 0 ? this.TabCreate : this.TabJoin;
                _updatingTab = true;
                try
                {
                    tab.SetChecked(true, false, false);
                }
                finally
                {
                    _updatingTab = false;
                }
            }
        }

        /// <summary>
        /// 进房 / 退房时调整联机面板顶部：未进房显示「创建 / 加入」选项卡，
        /// 进房后换成「返回联机大厅」+ 联机时长；底部随之切到房间摘要。
        /// </summary>
        private void UpdateRoomChrome(bool inRoom)
        {
            this.PanTabs.Visibility = inRoom ? Visibility.Collapsed : Visibility.Visible;
            this.PanInRoom.Visibility = inRoom ? Visibility.Visible : Visibility.Collapsed;
            if (inRoom)
            {
                this.PanCreate.Visibility = Visibility.Collapsed;
                this.PanJoin.Visibility = Visibility.Collapsed;
                this.PanRoom.Visibility = Visibility.Visible;
            }
            else
            {
                this.PanRoom.Visibility = Visibility.Collapsed;
                this.PanCreate.Visibility = _shownTab == 0 ? Visibility.Visible : Visibility.Collapsed;
                this.PanJoin.Visibility = _shownTab == 1 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        /// <summary>跳转到联机大厅页（过渡页 + 大厅 + 成员详情都在那一页里）。</summary>
        private void NavLobby()
        {
            try
            {
                ModMain.FrmMain?.PageChange((FormMain.PageStackData)FormMain.PageType.LinkLobby);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：跳转联机大厅失败");
            }
        }

        /// <summary>切换右侧面板：0 联机 / 1 设置。</summary>
        private void ShowPanel(int index)
        {
            FrameworkElement target = PaneAt(index);
            if (target is null)
                return;
            if (index == 0)
                UpdateRoomChrome(ModLinkSession.CurrentRole != ModLinkSession.Role.None);
            // 同步左侧导航选中态（RadioBox 联动会自动取消其余项）。
            // 仅对未选中项调用 SetChecked：已是选中态时重复 SetChecked(true)
            // 会无条件再次触发 Check 事件，经 NavCheck 回到本方法造成递归。
            if (!_updatingPanel)
            {
                MyListItem item = ItemAt(index);
                if (item is not null && !item.Checked)
                {
                    _updatingPanel = true;
                    try
                    {
                        item.SetChecked(true, false, false);
                    }
                    finally
                    {
                        _updatingPanel = false;
                    }
                }
            }
            if (index == _shownPanel && target.Visibility == Visibility.Visible)
                return;
            int oldIndex = _shownPanel;
            _shownPanel = index;
            // 未加载完成或用户关闭了动画时直接切换，避免动画起点取到空布局
            if (!this.IsLoaded || ModAnimation.AniControlEnabled != 0)
            {
                HardSwitch(index);
                return;
            }
            AniSwitch(oldIndex, index);
        }

        /// <summary>不做动画，直接切换。</summary>
        private void HardSwitch(int index)
        {
            ModAnimation.AniStop(PanelAniName);
            for (int i = 0; i < PanelCount; i++)
            {
                FrameworkElement pane = PaneAt(i);
                if (pane is null)
                    continue;
                pane.Visibility = i == index ? Visibility.Visible : Visibility.Collapsed;
                pane.Opacity = 1d;
                ResetAnimState(pane);
            }
        }

        /// <summary>
        /// 面板切换动画：旧面板淡出并上移，新面板错峰淡入回位，
        /// 与主页面切换（MyPageRight.TriggerEnterAnimation）保持一致的手感。
        /// </summary>
        private void AniSwitch(int oldIndex, int newIndex)
        {
            FrameworkElement newPane = PaneAt(newIndex);
            FrameworkElement oldPane = PaneAt(oldIndex);
            if (newPane is null)
                return;
            ModAnimation.AniStop(PanelAniName);
            // 除新旧两个面板外的其余面板直接收起，免得残留上一轮动画状态
            for (int i = 0; i < PanelCount; i++)
            {
                FrameworkElement pane = PaneAt(i);
                if (pane is null || i == newIndex || i == oldIndex)
                    continue;
                pane.Visibility = Visibility.Collapsed;
                pane.Opacity = 1d;
                ResetAnimState(pane);
            }
            newPane.Visibility = Visibility.Visible;
            newPane.Opacity = 1d;
            var ani = new List<ModAnimation.AniData>();
            int delay = 0;
            // 旧面板退出
            if (oldPane is not null && oldPane != newPane && oldPane.Visibility == Visibility.Visible)
            {
                foreach (FrameworkElement control in this.GetAllAnimControls(oldPane))
                {
                    control.IsHitTestVisible = false;
                    ani.Add(ModAnimation.AaOpacity(control, -1d, 70, delay));
                    ani.Add(ModAnimation.AaTranslateY(control, -6d, 70, delay));
                    delay += 15;
                }
                FrameworkElement fading = oldPane;
                ani.Add(ModAnimation.AaCode(() =>
                {
                    fading.Visibility = Visibility.Collapsed;
                    ResetAnimState(fading);
                }, 70, true));
                delay = Math.Max(delay, 40);
            }
            // 新面板进入：先把控件归位到 0，再淡入 + 回弹（16 → 0）
            int enterDelay = delay;
            foreach (FrameworkElement control in this.GetAllAnimControls(newPane))
            {
                control.IsHitTestVisible = true;
                control.Opacity = 0d;
                control.RenderTransform = new TranslateTransform(0d, -16d);
                ani.Add(ModAnimation.AaOpacity(control, 1d, 100, enterDelay, new ModAnimation.AniEaseOutFluent(ModAnimation.AniEasePower.Weak)));
                ani.Add(ModAnimation.AaTranslateY(control, 5d, 250, enterDelay, new ModAnimation.AniEaseOutFluent()));
                ani.Add(ModAnimation.AaTranslateY(control, 11d, 350, enterDelay, new ModAnimation.AniEaseOutBack()));
                enterDelay += 25;
            }
            ModAnimation.AniStart(ani, PanelAniName, true);
        }

        /// <summary>把面板内控件的透明度与位移复位，避免残留上一轮动画状态。</summary>
        private void ResetAnimState(FrameworkElement pane)
        {
            if (pane is null)
                return;
            foreach (FrameworkElement control in this.GetAllAnimControls(pane, true))
            {
                control.Opacity = 1d;
                control.IsHitTestVisible = true;
                if (control.RenderTransform is TranslateTransform)
                    control.RenderTransform = null;
            }
        }

        #endregion

        #region 联机设置

        // 加载设置时置位，避免把「读取」误当成用户改动又写回去
        private bool _loadingSettings;

        /// <summary>把 Settings 里的联机设置值填进各控件。</summary>
        private void LoadLinkSettings()
        {
            _loadingSettings = true;
            try
            {
                this.TextNick.Text = Settings.Get<string>("LinkUsername");
                this.ComboInterop.SelectedIndex = Math.Clamp(Settings.Get<int>("LinkInteropTarget"), 0, 2);
                this.ComboProtocol.SelectedIndex = Settings.Get<int>("LinkProtocolPreference") >= 1 ? 1 : 0;
                this.CheckLatency.Checked = Settings.Get<int>("LinkLatencyMode") == 1;
                this.CheckPunch.Checked = Settings.Get<bool>("LinkTryPunchSym");
                this.CheckIPv6.Checked = Settings.Get<bool>("LinkEnableIPv6");
                this.CheckSecure.Checked = Settings.Get<bool>("LinkSecureMode");
                this.CheckShareGame.Checked = Settings.Get<bool>("LinkSyncShareGame");
                this.CheckCliOutput.Checked = Settings.Get<bool>("LinkEnableCliOutput");
                this.TextCustomPeer.Text = Settings.Get<string>("LinkCustomPeer");
                this.ComboPeerPool.SelectedIndex = Math.Clamp(Settings.Get<int>("LinkPeerPool"), 0, 2);
                this.CheckAutoPort.Checked = Settings.Get<bool>("LinkAutoOpenPort");
                this.CheckAutoPack.Checked = Settings.Get<bool>("LinkAutoPack");
                this.CheckReportState.Checked = Settings.Get<bool>("LinkReportState");
                this.CheckShowEntry.Checked = Settings.Get<bool>("LinkShowEntry");
                this.TextPortStart.Text = ModLinkEasyTier.PortStartFromSettings().ToString();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "读取联机设置失败");
            }
            finally
            {
                _loadingSettings = false;
            }
        }

        /// <summary>把控件当前值写回 Settings（下一次建连时生效）。</summary>
        private void SaveLinkSettings()
        {
            if (_loadingSettings || !this.IsLoaded)
                return;
            try
            {
                if (Settings.Get<string>("LinkUsername") != this.TextNick.Text.Trim())
                    Settings.Set("LinkUsername", this.TextNick.Text.Trim());
                int protocol = this.ComboProtocol.SelectedIndex >= 1 ? 1 : 0;
                if (Settings.Get<int>("LinkProtocolPreference") != protocol)
                    Settings.Set("LinkProtocolPreference", protocol);
                int interop = this.ComboInterop.SelectedIndex < 0 ? 0 : this.ComboInterop.SelectedIndex;
                if (Settings.Get<int>("LinkInteropTarget") != interop)
                    Settings.Set("LinkInteropTarget", interop);
                int latency = this.CheckLatency.Checked ? 1 : 0;
                if (Settings.Get<int>("LinkLatencyMode") != latency)
                    Settings.Set("LinkLatencyMode", latency);
                if (Settings.Get<bool>("LinkTryPunchSym") != this.CheckPunch.Checked)
                    Settings.Set("LinkTryPunchSym", this.CheckPunch.Checked);
                if (Settings.Get<bool>("LinkEnableIPv6") != this.CheckIPv6.Checked)
                    Settings.Set("LinkEnableIPv6", this.CheckIPv6.Checked);
                if (Settings.Get<bool>("LinkSecureMode") != this.CheckSecure.Checked)
                    Settings.Set("LinkSecureMode", this.CheckSecure.Checked);
                if (Settings.Get<bool>("LinkSyncShareGame") != this.CheckShareGame.Checked)
                    Settings.Set("LinkSyncShareGame", this.CheckShareGame.Checked);
                if (Settings.Get<bool>("LinkEnableCliOutput") != this.CheckCliOutput.Checked)
                    Settings.Set("LinkEnableCliOutput", this.CheckCliOutput.Checked);
                if (Settings.Get<string>("LinkCustomPeer") != this.TextCustomPeer.Text.Trim())
                    Settings.Set("LinkCustomPeer", this.TextCustomPeer.Text.Trim());
                int pool = this.ComboPeerPool.SelectedIndex < 0 ? 0 : this.ComboPeerPool.SelectedIndex;
                if (Settings.Get<int>("LinkPeerPool") != pool)
                    Settings.Set("LinkPeerPool", pool);
                if (Settings.Get<bool>("LinkAutoOpenPort") != this.CheckAutoPort.Checked)
                    Settings.Set("LinkAutoOpenPort", this.CheckAutoPort.Checked);
                if (Settings.Get<bool>("LinkAutoPack") != this.CheckAutoPack.Checked)
                    Settings.Set("LinkAutoPack", this.CheckAutoPack.Checked);
                if (Settings.Get<bool>("LinkReportState") != this.CheckReportState.Checked)
                    Settings.Set("LinkReportState", this.CheckReportState.Checked);
                if (Settings.Get<bool>("LinkShowEntry") != this.CheckShowEntry.Checked)
                {
                    Settings.Set("LinkShowEntry", this.CheckShowEntry.Checked);
                    // 悬浮入口的显示判定要立刻重算，否则要等下一次联机状态变化才刷新
                    ModMain.FrmMain?.BtnExtraLink?.ShowRefresh();
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "保存联机设置失败");
            }
        }

        /// <summary>保存「端口起点」：留空回到默认 30000，非法值提示并还原。</summary>
        private void SavePortStart()
        {
            if (_loadingSettings || !this.IsLoaded)
                return;
            string text = (this.TextPortStart.Text ?? "").Trim();
            int value;
            if (string.IsNullOrEmpty(text))
            {
                if (Settings.Get<int>("LinkPortStart") != 30000)
                    Settings.Set("LinkPortStart", 30000);
                this.TextPortStart.Text = "30000";
                return;
            }
            if (!int.TryParse(text, out value) || value < 1025 || value > 65000)
            {
                ModMain.Hint("端口起点要填 1025–65000 之间的整数", ModMain.HintType.Red);
                this.TextPortStart.Text = ModLinkEasyTier.PortStartFromSettings().ToString();
                return;
            }
            if (Settings.Get<int>("LinkPortStart") != value)
                Settings.Set("LinkPortStart", value);
        }

        /// <summary>把联机设置恢复成默认值，并刷新控件显示。</summary>
        private void ResetLinkSettings()
        {
            foreach (string key in new[]
                     {
                         "LinkUsername", "LinkProtocolPreference", "LinkLatencyMode",
                         "LinkTryPunchSym", "LinkEnableIPv6", "LinkEnableCliOutput", "LinkCustomPeer",
                         "LinkInteropTarget", "LinkSecureMode", "LinkSyncShareGame", "LinkPeerPool",
                         "LinkAutoOpenPort", "LinkAutoPack", "LinkReportState", "LinkShowEntry", "LinkPortStart"
                     })
            {
                try
                {
                    Settings.Reset(key);
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "重置联机设置失败（" + key + "）");
                }
            }
            LoadLinkSettings();
            ModMain.Hint("联机设置已恢复默认", ModMain.HintType.Green);
        }

        #endregion

        #region 资源对比

        /// <summary>
        /// 取要扫描的实例目录：优先当前选中的实例，没有再让用户手动选。
        /// 只读操作，不会改动实例里的任何文件。
        /// </summary>
        private string PickSyncInstanceFolder()
        {
            ModMinecraft.McInstance selected = PageInstanceLeft.Instance;
            if (selected is not null && !string.IsNullOrWhiteSpace(selected.PathIndie) &&
                Directory.Exists(selected.PathIndie))
                return selected.PathIndie;
            return Dialogs.SelectFolder("选择实例文件夹（里面有 mods 的那一层）", false).FirstOrDefault();
        }

        private void ExportSyncManifest()
        {
            try
            {
                string folder = PickSyncInstanceFolder();
                if (string.IsNullOrEmpty(folder))
                    return;
                string instanceName = new DirectoryInfo(folder).Name;
                string path = Dialogs.SaveFile("保存资源清单", $"pclsync-{instanceName}.json", ModBase.PathTemp,
                    new[] { ("json", "联机资源清单") });
                if (string.IsNullOrEmpty(path))
                    return;
                ModMain.Hint("正在扫描实例并计算哈希，文件较多时需要等一会儿", ModMain.HintType.Blue);
                bool shareGame = Settings.Get<bool>("LinkSyncShareGame");
                // 直连地址用当前邀请码的完整 network-secret 加密：没有码就没法加密，也就不带地址
                string secret = null;
                if (shareGame && ModLinkSession.IsActive && !string.IsNullOrEmpty(ModLinkSession.InviteCode))
                {
                    try
                    {
                        secret = ModLinkCodec.Parse(ModLinkSession.InviteCode).FullSecret;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "[LinkSync] 解析当前邀请码失败，清单将不带直连地址");
                    }
                }
                new Thread(() =>
                {
                    try
                    {
                        ModLinkSync.Manifest manifest = ModLinkSync.Scan(folder, instanceName, fullGame: shareGame,
                            withFingerprint: true);
                        bool hasEndpoints = false;
                        if (shareGame && !string.IsNullOrEmpty(secret))
                        {
                            ModLinkSync.AttachEndpoints(manifest, secret);
                            hasEndpoints = !string.IsNullOrEmpty(manifest.PublisherEndpoints);
                        }
                        ModLinkSync.SaveManifest(manifest, path);
                        string scopeText = shareGame ? "完整实例" : "只内容型目录";
                        string endpointText = hasEndpoints ? "，含加密的直连地址" : "，不含直连地址（未建房或未解析到邀请码）";
                        ModBase.RunInUi(() => ModMain.Hint(
                            $"清单已生成（{scopeText}，{manifest.Files.Count} 个文件{endpointText}）：{path}",
                            ModMain.HintType.Green));
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "[LinkSync] 生成清单失败");
                        ModBase.RunInUi(() => ModMain.Hint("生成清单失败：" + ex.Message, ModMain.HintType.Red));
                    }
                }).Start();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[LinkSync] 生成清单入口异常");
                ModMain.Hint("生成清单失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        /// <summary>取当前邀请码的完整密钥（用于解密清单里的直连地址）；没房没码就返回 null。</summary>
        private static string CurrentSyncSecret()
        {
            try
            {
                if (ModLinkSession.IsActive && !string.IsNullOrEmpty(ModLinkSession.InviteCode))
                    return ModLinkCodec.Parse(ModLinkSession.InviteCode).FullSecret;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[LinkSync] 解析当前邀请码失败");
            }
            return null;
        }

        /// <summary>
        /// 房主侧：扫描当前实例 → 开只读共享服务 → 生成带加密直连地址的清单。
        /// 清单存到启动器临时目录，路径直接提示给用户，省掉一次落盘选择。
        /// </summary>
        private void ShareSyncResources()
        {
            try
            {
                string folder = PickSyncInstanceFolder();
                if (string.IsNullOrEmpty(folder))
                    return;
                bool shareGame = Settings.Get<bool>("LinkSyncShareGame");
                string instanceName = new DirectoryInfo(folder).Name;
                string secret = CurrentSyncSecret();
                ModMain.Hint("正在扫描实例并计算哈希，文件较多时需要等一会儿", ModMain.HintType.Blue);
                new Thread(() =>
                {
                    try
                    {
                        ModLinkSync.Manifest manifest = ModLinkSync.Scan(folder, instanceName, fullGame: shareGame,
                            withFingerprint: true);
                        if (secret is not null)
                            ModLinkSync.AttachEndpoints(manifest, secret);
                        List<(string, string)> whitelist = manifest.Files
                            .Select(entry => (entry.Path, Path.Combine(folder, entry.Path.Replace('/', Path.DirectorySeparatorChar)))
                            ).ToList();
                        // 端口被占用（上一轮没停、或游戏本身占了）时这里会抛，直接报给用户
                        _syncServer?.Dispose();
                        _syncServer = null;
                        ModLinkTransfer.Server server = new ModLinkTransfer.Server(ModLinkTransfer.DefaultPort, whitelist);
                        server.Start();
                        string path = Path.Combine(ModBase.PathTemp, $"pclsync-{instanceName}.json");
                        ModLinkSync.SaveManifest(manifest, path);
                        ModBase.RunInUi(() =>
                        {
                            _syncServer = server;
                            string scopeText = shareGame ? "完整实例" : "只内容型目录";
                            string endpointText = string.IsNullOrEmpty(manifest.PublisherEndpoints)
                                ? "不含直连地址（需先建房或用「生成清单」手动加密）"
                                : "含加密的直连地址";
                            ModMain.Hint(
                                $"已开始共享（{scopeText}，{whitelist.Count} 个文件{endpointText}），端口 {server.Port}。清单：{path}",
                                ModMain.HintType.Green);
                        });
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "[LinkSync] 开始共享失败");
                        ModBase.RunInUi(() => ModMain.Hint(
                            "开始共享失败：" + ex.Message + "（端口 25566 可能被占用）", ModMain.HintType.Red));
                    }
                }).Start();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[LinkSync] 开始共享入口异常");
                ModMain.Hint("开始共享失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        /// <summary>
        /// 加入者侧：读房主清单 → 扫目标目录 → 只下载「缺少」与「内容不一致」的文件。
        /// 目标是新建的空实例时，等于把整个实例补齐；目标里已有的正确文件不会重复下载。
        /// </summary>
        private void PullSyncFiles()
        {
            try
            {
                string manifestPath = Dialogs.SelectFile("选择房主发给你的资源清单", false, ModBase.PathTemp,
                    new[] { (new[] { "json" }, "联机资源清单") }).FirstOrDefault();
                if (string.IsNullOrEmpty(manifestPath))
                    return;
                ModLinkSync.Manifest host = ModLinkSync.LoadManifest(manifestPath);
                string folder = Dialogs.SelectFolder("选择目标实例文件夹（建议用新建的空实例）", false).FirstOrDefault();
                if (string.IsNullOrEmpty(folder))
                    return;
                string instanceName = new DirectoryInfo(folder).Name;
                string secret = CurrentSyncSecret();
                ModMain.Hint("正在对比本地文件", ModMain.HintType.Blue);
                new Thread(() =>
                {
                    try
                    {
                        // 按房主清单的范围扫，不能按本地开关：房主给的是完整实例就得整片比
                        bool fullGame = host.Scope == ModLinkSync.ScopeFull;
                        ModLinkSync.Manifest local = ModLinkSync.Scan(folder, instanceName, fullGame: fullGame);
                        ModLinkSync.Diff diff = ModLinkSync.Compare(host, local);
                        List<ModLinkSync.Entry> needed = new List<ModLinkSync.Entry>(diff.Missing);
                        // Changed 里存的是「房主 / 本地」成对条目，下载要拿房主那一份
                        foreach (ModLinkSync.Entry[] pair in diff.Changed)
                        {
                            if (pair.Length > 0)
                                needed.Add(pair[0]);
                        }
                        if (needed.Count == 0)
                        {
                            ModBase.RunInUi(() =>
                            {
                                string extraText = diff.Extra.Count > 0
                                    ? $"（本地多出 {diff.Extra.Count} 个文件，不会删除）"
                                    : "";
                                ModMain.Hint("已经和房主一致，不需要下载" + extraText, ModMain.HintType.Green);
                            });
                            return;
                        }
                        long totalBytes = needed.Sum(entry => entry.Size);
                        // 第一优先：能反查到官方文件的，让用户自己从 CDN 下 —— 不占房主上行，也不压联机节点
                        List<ModLinkResolve.Resolved> resolved;
                        try
                        {
                            resolved = ModLinkResolve.ResolveAsync(needed).GetAwaiter().GetResult();
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn(ex, "[LinkSync] 官方渠道反查失败，全部改走房主直传");
                            resolved = new List<ModLinkResolve.Resolved>();
                        }
                        Dictionary<string, string> officialUrls = resolved
                            .GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
                            .ToDictionary(g => g.Key, g => g.First().Url, StringComparer.OrdinalIgnoreCase);
                        List<string> officialSources = resolved
                            .GroupBy(r => r.Source)
                            .Select(g => $"{g.Key} {g.Count()} 个")
                            .ToList();
                        List<ModLinkSync.Entry> remaining = needed
                            .Where(entry => !officialUrls.ContainsKey(entry.Path))
                            .ToList();

                        int done = 0;
                        foreach (ModLinkSync.Entry entry in needed)
                        {
                            if (!officialUrls.TryGetValue(entry.Path, out string officialUrl))
                                continue;
                            string destination = Path.Combine(folder, entry.Path.Replace('/', Path.DirectorySeparatorChar));
                            ModLinkTransfer.DownloadUrlAsync(officialUrl, destination, entry.Sha256)
                                .GetAwaiter().GetResult();
                            done++;
                            int snapshot = done;
                            string current = entry.Path;
                            ModBase.RunInUi(() => ModMain.Hint(
                                $"[{snapshot}/{needed.Count}] 官方渠道 {current}", ModMain.HintType.Blue));
                        }

                        // 直连地址优先：内网 IPv4 最快，IPv6 次之；都不通才走联机隧道
                        List<string> endpoints = new List<string>();
                        if (secret is not null && !string.IsNullOrEmpty(host.PublisherEndpoints))
                        {
                            try
                            {
                                endpoints.AddRange(ModLinkSync.OpenEndpoints(secret, host.PublisherEndpoints));
                            }
                            catch (Exception ex)
                            {
                                Logger.Warn(ex, "[LinkSync] 解密清单里的直连地址失败（多半是邀请码不匹配）");
                            }
                        }
                        if (ModLinkSession.IsActive)
                            endpoints.Add(ModLinkInterop.PclNextOverlayIp + ":" + ModLinkTransfer.DefaultPort);
                        string endpoint = remaining.Count > 0
                            ? ModLinkTransfer.PickEndpointAsync(endpoints).GetAwaiter().GetResult()
                            : null;
                        if (remaining.Count > 0 && endpoint is null)
                        {
                            List<string> unresolved = remaining.Select(e => e.Path).ToList();
                            ModBase.RunInUi(() => ModMain.MyMsgBox(
                                $"官方渠道查到 {officialUrls.Count} 个文件，还剩 {remaining.Count} 个需要房主直传，但连不上房主的共享服务。\n\n" +
                                $"试过的地址：{string.Join("、", endpoints)}\n\n没下到的文件：\n• " +
                                string.Join("\n• ", unresolved.Take(20)) +
                                (unresolved.Count > 20 ? $"\n…… 共 {unresolved.Count} 个" : "") +
                                "\n\n请确认房主已经点了「开始共享」，或稍后重试。",
                                "资源下载", "知道了"));
                            return;
                        }
                        foreach (ModLinkSync.Entry entry in remaining)
                        {
                            string destination = Path.Combine(folder, entry.Path.Replace('/', Path.DirectorySeparatorChar));
                            ModLinkTransfer.DownloadFileAsync(endpoint, entry.Path, destination, entry.Sha256)
                                .GetAwaiter().GetResult();
                            done++;
                            int snapshot = done;
                            string current = entry.Path;
                            ModBase.RunInUi(() => ModMain.Hint(
                                $"[{snapshot}/{needed.Count}] 从房主直传 {current}", ModMain.HintType.Blue));
                        }
                        string officialText = officialSources.Count > 0
                            ? $"其中 {officialUrls.Count} 个来自官方渠道（{string.Join("、", officialSources)}），" +
                              $"房主直传 {remaining.Count} 个；"
                            : $"全部 {remaining.Count} 个由房主直传；";
                        ModBase.RunInUi(() => ModMain.MyMsgBox(
                            $"下载完成：{done} 个文件，共 {FormatBytes(totalBytes)}。\n" +
                            officialText + "\n" +
                            (endpoint is not null ? $"直传用的地址：{endpoint}\n" : "") +
                            (diff.Extra.Count > 0 ? $"本地多出的 {diff.Extra.Count} 个文件没有动，需要的话自己删。" : ""),
                            "资源下载", "知道了"));
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "[LinkSync] 下载缺失文件失败");
                        ModBase.RunInUi(() => ModMain.Hint("下载失败：" + ex.Message, ModMain.HintType.Red));
                    }
                }).Start();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[LinkSync] 下载入口异常");
                ModMain.Hint("下载失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        private static string FormatBytes(long bytes)
        {
            if (bytes < 1024)
                return bytes + " B";
            if (bytes < 1024 * 1024)
                return (bytes / 1024.0).ToString("0.0") + " KB";
            if (bytes < 1024L * 1024 * 1024)
                return (bytes / 1024.0 / 1024).ToString("0.0") + " MB";
            return (bytes / 1024.0 / 1024 / 1024).ToString("0.00") + " GB";
        }

        private void CompareSyncManifest()
        {
            try
            {
                string manifestPath = Dialogs.SelectFile("选择房主发给你的资源清单", false, ModBase.PathTemp,
                    new[] { (new[] { "json" }, "联机资源清单") }).FirstOrDefault();
                if (string.IsNullOrEmpty(manifestPath))
                    return;
                string folder = PickSyncInstanceFolder();
                if (string.IsNullOrEmpty(folder))
                    return;
                ModLinkSync.Manifest host = ModLinkSync.LoadManifest(manifestPath);
                string instanceName = new DirectoryInfo(folder).Name;
                ModMain.Hint("正在扫描本机实例，文件较多时需要等一会儿", ModMain.HintType.Blue);
                new Thread(() =>
                {
                    try
                    {
                        // 本地按房主清单的范围扫：房主给的是完整实例，本地就必须按完整实例比，
                        // 否则 config / 键位那一块会被整片误报成「缺少」
                        bool fullGame = host.Scope == ModLinkSync.ScopeFull;
                        ModLinkSync.Manifest local = ModLinkSync.Scan(folder, instanceName, fullGame: fullGame);
                        ModLinkSync.Diff diff = ModLinkSync.Compare(host, local);
                        string text = ModLinkSync.Describe(diff, host.Scope);
                        ModBase.RunInUi(() =>
                        {
                            if (diff.IsClean)
                                ModMain.Hint("与房主的清单完全一致，可以直接进服", ModMain.HintType.Green);
                            ModMain.MyMsgBox(text, "联机资源对比", "知道了");
                        });
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "[LinkSync] 对比清单失败");
                        ModBase.RunInUi(() => ModMain.Hint("对比失败：" + ex.Message, ModMain.HintType.Red));
                    }
                }).Start();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[LinkSync] 对比清单入口异常");
                ModMain.Hint("对比失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        #endregion

        #region 交互

        private void CreateRoom()
        {
            if (ModLinkSession.IsActive)
            {
                ModMain.Hint("请先退出当前房间", ModMain.HintType.Blue);
                return;
            }
            bool interop = ModLinkInterop.GetHostKind() != LobbyKind.PclNext;
            string raw = (this.TextHostPort.Text ?? "").Trim();
            if (string.IsNullOrEmpty(raw))
            {
                if (interop)
                {
                    // 互通大厅（CE / 陶瓦）建房时端口就必须存在，不能让成员进房后再等房主开服
                    ModMain.Hint("与 PCL2-CE / 陶瓦 互通建房必须填端口：先在游戏里进入世界并【对局域网开放】，再点「自动检查」自动识别", ModMain.HintType.Red);
                    this.TextHostPort.Focus();
                    return;
                }
                // 仅 pcl-next：留空 = 先建房，端口等游戏开局域网后自动识别（房主换实例也不用重建房间）
                _ = ModLinkSession.CreateRoomAsync();
                NavLobby();
                return;
            }
            if (!int.TryParse(raw, out int port) || port <= 0 || port > 65535)
            {
                ModMain.Hint("服务器端口需要是 1-65535 之间的数字，或直接留空", ModMain.HintType.Red);
                return;
            }
            // 手动填的端口必须真的是 Minecraft 服务端：握手验证放到后台，避免 UI 卡住
            this.BtnCreate.IsEnabled = false;
            this.BtnCheckPort.IsEnabled = false;
            Task.Run(() => ModLinkProbe.IsMinecraftServer(port)).ContinueWith(task =>
            {
                bool ok = false;
                try
                {
                    ok = task.Result;
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "联机：校验局域网端口失败");
                }
                ModBase.RunInUi(() =>
                {
                    this.BtnCreate.IsEnabled = true;
                    this.BtnCheckPort.IsEnabled = true;
                    if (!ok)
                    {
                        ModMain.Hint($"端口 {port} 上没检测到 Minecraft 服务端。确认游戏已经进入世界并【对局域网开放】，或点「自动检查」重新识别", ModMain.HintType.Red);
                        return;
                    }
                    _ = ModLinkSession.CreateAsync((ushort)port);
                    NavLobby();
                });
            });
        }

        /// <summary>「自动检查」：从当前运行的游戏日志 / 监听口里找出 MC 局域网端口，并验证协议。</summary>
        private void CheckPort()
        {
            this.BtnCheckPort.IsEnabled = false;
            Task.Run(() =>
            {
                int port = 0;
                string source = "";
                if (ModLinkRuntime.HasGame)
                {
                    // 后台盯梢已经拿到的端口先信一次（它同样过了 MC 协议校验）
                    if (ModLinkRuntime.LanPort > 0 && ModLinkProbe.IsMinecraftServer(ModLinkRuntime.LanPort))
                    {
                        port = ModLinkRuntime.LanPort;
                        source = ModLinkRuntime.PortSource;
                    }
                    else
                    {
                        port = ModLinkProbe.DetectNow(ModLinkRuntime.InstancePath, ModLinkRuntime.Pid,
                            new[] { ModLinkTransfer.DefaultPort }, out source);
                    }
                }
                return (port, source);
            }).ContinueWith(task =>
            {
                int port = 0;
                string source = "";
                try
                {
                    (port, source) = task.Result;
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "联机：自动检查端口失败");
                }
                ModBase.RunInUi(() =>
                {
                    this.BtnCheckPort.IsEnabled = true;
                    if (!ModLinkRuntime.HasGame)
                    {
                        ModMain.Hint("还没检测到正在运行的游戏。先在联机大厅启动游戏，进入世界后选择【对局域网开放】，再回来点「自动检查」", ModMain.HintType.Blue);
                        return;
                    }
                    if (port <= 0)
                    {
                        ModMain.Hint("没找到可用的局域网端口：确认已进入世界并点了【对局域网开放】，MC 会在聊天栏显示端口", ModMain.HintType.Red);
                        return;
                    }
                    this.TextHostPort.Text = port.ToString();
                    ModMain.Hint($"已找到端口 {port}（{source}），并确认它是 Minecraft 服务端", ModMain.HintType.Green);
                });
            });
        }

        private void JoinFromInput()
        {
            JoinInternal(this.TextJoinCode.Text);
        }

        internal void JoinInternal(string code)
        {
            if (ModLinkSession.IsActive)
            {
                ModMain.Hint("请先退出当前房间", ModMain.HintType.Blue);
                return;
            }
            // 四类码都要能进（pcl-next 短码 / PCL2-CE 的 U/ 码 / 陶瓦码 / PCL2-CE 旧数字码）
            string cleaned = ModLinkInterop.ExtractCode(code);
            try
            {
                ModLinkInterop.Parse(cleaned);
            }
            catch (ArgumentException ex)
            {
                ModMain.Hint(ex.Message, ModMain.HintType.Red);
                return;
            }
            _lastCode = cleaned;
            this.TextJoinCode.Text = cleaned;
            ShowTab(1);
            _ = ModLinkSession.JoinAsync(cleaned, this.TextDirect?.Text);
            NavLobby();
        }

        private void PasteCode()
        {
            try
            {
                string clip = Clipboard.GetText();
                if (string.IsNullOrWhiteSpace(clip))
                {
                    ModMain.Hint("剪贴板里没有文字", ModMain.HintType.Blue);
                    return;
                }
                this.TextJoinCode.Text = ModLinkInterop.ExtractCode(clip);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "读取剪贴板失败");
                ModMain.Hint("读取剪贴板失败", ModMain.HintType.Red);
            }
        }

        private void CopyText(string text, string what)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;
            try
            {
                Clipboard.SetText(text);
                ModMain.Hint(what + "已复制到剪贴板", ModMain.HintType.Green);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "复制" + what + "失败");
                ModMain.Hint("复制失败，请手动选中后复制", ModMain.HintType.Red);
            }
        }

        private void OpenLink(string url)
        {
            try
            {
                ModBase.OpenWebsite(url);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "打开链接失败");
            }
        }

        #endregion

        #region 界面刷新

        private void RefreshUi()
        {
            if (this.LabStatus is null)
                return;
            ModLinkSession.Stage stage = ModLinkSession.CurrentStage;
            ModLinkSession.Role role = ModLinkSession.CurrentRole;
            bool active = ModLinkSession.IsActive;
            bool inRoom = role != ModLinkSession.Role.None;
            this.LabStatus.Text = ModLinkSession.StatusText;

            this.DotStatus.Fill = stage switch
            {
                ModLinkSession.Stage.Ready => BrushOk,
                ModLinkSession.Stage.Failed => BrushFail,
                ModLinkSession.Stage.Preparing => BrushBusy,
                ModLinkSession.Stage.Connecting => BrushBusy,
                _ => BrushIdle
            };

            this.BtnCreate.IsEnabled = !active;
            this.BtnJoin.IsEnabled = !active;
            this.BtnLeave.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

            // 进房 / 退房时切换顶部：选项卡 ↔ (返回联机大厅 + 联机时长)，底部切到房间摘要。
            // 只在角色变化时切选项卡，避免用户正停在「加入」时被状态刷新拽回「创建」。
            UpdateRoomChrome(inRoom);
            if (role != _lastRole)
            {
                ModLinkSession.Role previous = _lastRole;
                _lastRole = role;
                if (!inRoom && _shownPanel == 0)
                    ShowTab(0);
                // 成员一进房就把当前版本文件夹切到联机实例根：下载来的包直接装进去，装完就能选
                if (role == ModLinkSession.Role.Joiner && previous == ModLinkSession.Role.None)
                    ModLinkPack.EnterLobby();
            }

            if (inRoom)
                RefreshRoomCard(stage, role);
            RefreshDuration();
        }

        /// <summary>刷新「联机时长」：从会话 Ready 那一刻算起，退房后归零。</summary>
        private void RefreshDuration()
        {
            if (this.LabSessionTime is null)
                return;
            bool active = ModLinkSession.IsActive;
            this.LabSessionTime.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            if (!active)
                return;
            TimeSpan elapsed = ModLinkSession.Elapsed;
            this.LabSessionTime.Text = elapsed.TotalHours >= 1
                ? $"联机时长 {(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
                : $"联机时长 {elapsed.Minutes:00}:{elapsed.Seconds:00}";
        }

        /// <summary>填充房间卡片：房主、房主 ID、延迟、房间号、邀请码、游戏内地址与成员列表。</summary>
        private void RefreshRoomCard(ModLinkSession.Stage stage, ModLinkSession.Role role)
        {
            bool ready = stage == ModLinkSession.Stage.Ready;
            string hostName = ModLinkSession.HostDisplayName;
            string hostId = ModLinkSession.HostMachineId;
            int ping = ModLinkSession.HostPingMs;

            this.LabRoomHost.Text = string.IsNullOrEmpty(hostName) ? "—" : hostName;
            this.TextRoomHostId.Text = hostId;
            this.BtnCopyHostId.IsEnabled = !string.IsNullOrEmpty(hostId);
            // 角色行顺带显示「当前游戏槽位」：换实例、开局域网后这里会跟着变
            bool isHost = ModLinkSession.IsHost;
            string gameText;
            if (isHost)
            {
                gameText = ModLinkRuntime.HasGame
                    ? $"当前游戏 {ModLinkRuntime.InstanceName}" +
                      (ModLinkRuntime.LanPort > 0
                          ? $"（端口 {ModLinkRuntime.LanPort}，{ModLinkRuntime.PortSource}）"
                          : "（等待开局域网）")
                    : "尚未启动游戏";
            }
            else
            {
                gameText = ModLinkSession.GamePort > 0
                    ? $"房主游戏 {ModLinkSession.GameInstance}（端口 {ModLinkSession.GamePort}）"
                    : "房主尚未开服";
            }
            this.LabRoomRole.Text = (isHost ? "本机是房主 · " : "本机是成员 · ") + gameText;
            this.LabRoomPing.Text = ping >= 0 ? ping + " ms" : "—";
            this.LabRoomNumber.Text = string.IsNullOrEmpty(ModLinkSession.RoomNumber) ? "—" : ModLinkSession.RoomNumber;
            this.TextRoomCode.Text = string.IsNullOrEmpty(ModLinkSession.InviteCode) ? "（尚未生成）" : ModLinkSession.InviteCode;
            this.BtnCopyRoomCode.IsEnabled = !string.IsNullOrEmpty(ModLinkSession.InviteCode);

            bool showAddress = role == ModLinkSession.Role.Joiner && ready && ModLinkSession.LocalJoinPort > 0;
            this.PanRoomAddress.Visibility = showAddress ? Visibility.Visible : Visibility.Collapsed;
            if (showAddress)
                this.TextRoomAddress.Text = "127.0.0.1:" + ModLinkSession.LocalJoinPort;
        }

        private void ImportLocalPack()
        {
            string path = Dialogs.SelectFile("选择联机导入包", false, filter: new[]
            {
                (new[] { "pcln", "zip" }, "联机导入包 (*.pcln)")
            }).FirstOrDefault();
            if (string.IsNullOrEmpty(path))
                return;
            ImportLocalPackFile(path);
        }

        /// <summary>两边都能用：给定本地联机包路径，跳过直传直接导入（大厅页也会调用）。</summary>
        internal static void ImportLocalPackFile(string path)
        {
            try
            {
                ModLinkPack.ImportPackage(path);
                ModMain.Hint("已交给导入包安装流程，装完会在「版本选择 → 联机实例」里出现", ModMain.HintType.Green);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：导入本地联机包失败");
                ModMain.Hint("导入失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        #endregion

    }
}
