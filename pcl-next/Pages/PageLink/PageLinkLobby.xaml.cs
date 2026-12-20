using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using MeloongCore;
using MeloongCore.Wpf;

namespace PCL
{

    /// <summary>
    /// 联机大厅：过渡加载（启动动画 + 总进度）→ 大厅（左侧大厅信息 / 右侧成员卡片）→ 成员详情。
    /// <para>
    /// 数据全部来自 <see cref="ModLinkSession"/> 与 <see cref="ModLinkRuntime"/>，本页只负责呈现：
    /// 协议、端口、联机包分发都在模块层，界面不做任何推断。
    /// </para>
    /// </summary>
    public partial class PageLinkLobby
    {

        #region 状态

        private static readonly SolidColorBrush BrushOk = new SolidColorBrush(Color.FromRgb(0x35, 0xA1, 0x73));
        private static readonly SolidColorBrush BrushFail = new SolidColorBrush(Color.FromRgb(0xE0, 0x5A, 0x5A));
        private static readonly SolidColorBrush BrushBusy = new SolidColorBrush(Color.FromRgb(0x2E, 0x7C, 0xD7));
        private static readonly SolidColorBrush BrushIdle = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));

        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        private readonly Dictionary<string, List<int>> _pingHistory = new Dictionary<string, List<int>>();
        private readonly Dictionary<string, DateTime> _pingSampleAt = new Dictionary<string, DateTime>();

        /// <summary>成员卡片的签名；变了才重建，避免每 0.5 秒刷一次把鼠标点没了。</summary>
        private string _cardSignature = "";
        /// <summary>当前详情页展示的机器识别码。</summary>
        private string _detailId = "";
        /// <summary>过渡页是否已经结束（进入大厅后不再回加载页）。</summary>
        private bool _loadingDone;
        /// <summary>进入 Ready 阶段的时刻（TickCount64），0 表示还没进入；用于给进度条收尾兜底。</summary>
        private long _readyAt;
        /// <summary>Ready 之后进度条最多再走多久（毫秒）就强制满格：终态不该继续「缓慢爬升」。</summary>
        private const long ReadySettleMilliseconds = 400;
        /// <summary>满格后的停留节拍：先亮一下「已完成」，再切到大厅，否则切换动画会被同帧覆盖。</summary>
        private readonly DispatcherTimer _finishTimer = new() { Interval = TimeSpan.FromMilliseconds(380) };
        private bool _finishing;
        private Brush? _barBrushDefault;
        /// <summary>当前可直接连接的游戏地址（成员是本机转发口，房主是直连地址）。</summary>
        private string _address = "";
        /// <summary>成员侧联机包下载 / 导入进行中，防止重复点击导致重复导入。</summary>
        private bool _downloadingPack;

        #endregion

        public PageLinkLobby()
        {
            InitializeComponent();
            Loaded += (_, __) =>
            {
                StartTimer();
                RefreshAll();
            };
            Unloaded += (_, __) => StopTimers();
            PageEnter += () =>
            {
                StartTimer();
                RefreshAll();
            };
            PageExit += () => StopTimers();

            _timer.Tick += (_, __) => Tick();
            _barBrushDefault = RectLoadBar.Background;
            _finishTimer.Tick += (_, __) =>
            {
                _finishTimer.Stop();
                if (_loadingDone) return;
                _loadingDone = true;
                EnterLobby();
            };
            PanLoadBar.SizeChanged += (_, __) => RefreshLoadBar();

            BtnLoadRetry.Click += (_, __) => BtnLoadRetry_Click();
            BtnLoadBack.Click += (_, __) => BackToLink();
            BtnDetailBack.Click += (_, __) => CloseDetail();
            ItemCopyInvite.Click += (_, __) => CopyText(ModLinkSession.InviteCode, "大厅编号");
            ItemCopyAddress.Click += (_, __) => CopyText(_address, "游戏地址");
            ItemToLaunch.Click += (_, __) => NavTo(FormMain.PageType.Launch);
            ItemLeave.Click += (_, __) => LeaveRoom();
            BtnCopyIp.Click += (_, __) => CopyText(LabDetailIp.Text, "连接 IP");
            BtnOpenPort.Click += (_, __) =>
            {
                ModLinkRuntime.ConfirmPendingPort();
                ModMain.Hint("已向大厅成员开放端口 " + ModLinkRuntime.LanPort, ModMain.HintType.Green);
                RefreshAll();
            };
            BtnManualPort.Click += (_, __) => ManualPort();
            BtnMakePack.Click += (_, __) =>
            {
                if (!ModLinkRuntime.HasGame)
                {
                    ModMain.Hint("先在大厅里启动游戏，再生成联机包", ModMain.HintType.Blue);
                    return;
                }
                ModLinkRuntime.PreparePackage();
                ModMain.Hint("正在生成联机包，完成后会自动分发给成员", ModMain.HintType.Blue);
                RefreshAll();
            };
            BtnDownloadPack.Click += (_, __) => DownloadPack();
            BtnLocalPack.Click += (_, __) => ImportLocalPack();
        }

        #region 生命周期

        private void StartTimer()
        {
            if (!_timer.IsEnabled)
                _timer.Start();
        }

        /// <summary>
        /// 页面离开时停掉两个定时器（2026-12-19 修复）。
        /// <para>
        /// 只停 <see cref="_timer"/> 是不够的：进度满格后还有 380ms 的收尾窗口由
        /// <see cref="_finishTimer"/> 负责切页。用户在这个窗口里点「返回」离开，
        /// 收尾定时器仍会 tick，把 <c>_loadingDone</c> 置 true 并在已卸载的页面上跑 <see cref="EnterLobby"/>；
        /// 下次进来 <see cref="RefreshLoading"/> 看到 <c>_loadingDone</c> 直接 return，
        /// 界面就停在「加载 100%」再也不进大厅。这里连同收尾状态一起复位，让下一次进入重新走完整动画。
        /// </para>
        /// </summary>
        private void StopTimers()
        {
            _timer.Stop();
            _finishTimer.Stop();
            if (_finishing)
            {
                _finishing = false;
                RectLoadBar.Background = _barBrushDefault;
            }
        }

        private void Tick()
        {
            if (!IsLoaded)
                return;
            if (!ModLinkSession.IsActive)
            {
                _timer.Stop();
                if (!_loadingDone)
                {
                    LabLoadTitle.Text = "联机已结束";
                    LabLoadDesc.Text = "房间已经关闭，返回联机页重新创建或加入。";
                    PanLoadActions.Visibility = Visibility.Visible;
                    BtnLoadRetry.Visibility = Visibility.Collapsed;
                }
                return;
            }
            RefreshLoading();
            RefreshLobby();
            SamplePings();
            if (PanMemberDetail.Visibility == Visibility.Visible)
                RefreshDetail();
        }

        #endregion

        #region 过渡页

        private void RefreshLoading()
        {
            if (_loadingDone)
                return;
            ModLinkSession.Stage stage = ModLinkSession.CurrentStage;
            bool ready = stage == ModLinkSession.Stage.Ready;
            double target = stage switch
            {
                ModLinkSession.Stage.Preparing => 45d,
                ModLinkSession.Stage.Connecting => 80d,
                ModLinkSession.Stage.Ready => 100d,
                ModLinkSession.Stage.Failed => ModLinkRuntime2Progress(),
                _ => 0d
            };
            if (ready)
            {
                // Ready 是终态，最后一段不能再按 0.12 做渐近逼近：
                // 500ms 一帧、每帧只吃掉 12% 的差值，从 80% 爬到 99% 要十几秒，
                // 界面上就是「标题已经写着进入大厅了，进度条却卡在 91%」。
                // 这里改成每帧至少 5%、并按时间兜底，最多两帧就收尾。
                if (_readyAt == 0) _readyAt = Environment.TickCount64;
                _progress = Math.Min(100d, _progress + Math.Max(5d, (100d - _progress) * 0.5d));
                if (Environment.TickCount64 - _readyAt >= ReadySettleMilliseconds) _progress = 100d;
            }
            else
            {
                _readyAt = 0;
                _progress += (target - _progress) * 0.12d;
            }
            RefreshLoadBar();

            bool host = ModLinkSession.IsHost;
            switch (stage)
            {
                case ModLinkSession.Stage.Preparing:
                    LabLoadTitle.Text = host ? "正在创建联机大厅" : "正在加入联机大厅";
                    break;
                case ModLinkSession.Stage.Connecting:
                    LabLoadTitle.Text = "正在建立联机网络";
                    break;
                case ModLinkSession.Stage.Ready:
                    // 进度没走完之前先说「正在进入」，避免「已进入大厅 + 还在加载」的自相矛盾
                    LabLoadTitle.Text = _progress >= 100d ? "已进入联机大厅" : "正在进入联机大厅";
                    break;
                case ModLinkSession.Stage.Failed:
                    LabLoadTitle.Text = "联机没有建立起来";
                    break;
            }
            LabLoadDesc.Text = ModLinkSession.StatusText;
            LabLoadPct.Text = $"{Math.Round(_progress):0}%";

            if (stage == ModLinkSession.Stage.Failed)
            {
                PanLoadActions.Visibility = Visibility.Visible;
                BtnLoadRetry.Visibility = Visibility.Visible;
                _timer.Stop();
                return;
            }
            if (ready && _progress >= 100d)
            {
                // 满格后先停一拍（进度条变绿、标题改成「已进入联机大厅」），
                // 再由 _finishTimer 触发切页：没有这一拍，100% 与切换在同一帧完成，
                // 用户只看到界面直接换版，等于没有动画。
                if (!_finishing)
                {
                    _finishing = true;
                    _readyAt = 0;
                    RectLoadBar.Background = BrushOk;
                    LabLoadTitle.Text = "已进入联机大厅";
                    _finishTimer.Start();
                }
            }
            else if (_finishing)
            {
                _finishing = false;
                _finishTimer.Stop();
                RectLoadBar.Background = _barBrushDefault;
            }
        }

        private double ModLinkRuntime2Progress()
        {
            return _progress > 0 ? _progress : 10d;
        }

        private void RefreshLoadBar()
        {
            double full = PanLoadBar.ActualWidth;
            RectLoadBar.Width = Math.Max(0d, full * Math.Clamp(_progress, 0d, 100d) / 100d);
        }

        private void EnterLobby()
        {
            // 交叉过渡（2026-12-19 加强版）：加载卡上滑淡出 + 大厅自下方滑入、淡入并轻微放大。
            // 之前只有 240ms 的淡入，且两页同色同位置，观感上等于没有动画；
            // 位移（48px）+ 缩放（0.94→1）才是肉眼能立刻看出来的「换页」信号。
            var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
            var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
            var outDur = TimeSpan.FromMilliseconds(220);
            var inDur = TimeSpan.FromMilliseconds(380);

            var outSlide = new TranslateTransform(0d, 0d);
            PanLoading.RenderTransform = outSlide;
            var fadeOut = new DoubleAnimation(1d, 0d, outDur)
            {
                EasingFunction = easeIn,
                FillBehavior = FillBehavior.Stop,
            };
            fadeOut.Completed += (_, __) =>
            {
                PanLoading.Visibility = Visibility.Collapsed;
                PanLoading.Opacity = 1d;
                PanLoading.RenderTransform = Transform.Identity;
            };
            PanLoading.BeginAnimation(OpacityProperty, fadeOut);
            outSlide.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0d, -28d, outDur) { EasingFunction = easeIn, FillBehavior = FillBehavior.Stop });

            PanLobby.Visibility = Visibility.Visible;
            PanLobby.Opacity = 0d;
            PanLobby.RenderTransformOrigin = new Point(0.5d, 0.5d);
            var scale = new ScaleTransform(0.94d, 0.94d);
            var slide = new TranslateTransform(0d, 48d);
            var group = new TransformGroup();
            group.Children.Add(scale);
            group.Children.Add(slide);
            PanLobby.RenderTransform = group;

            var begin = TimeSpan.FromMilliseconds(80);
            PanLobby.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0d, 1d, inDur) { EasingFunction = easeOut, BeginTime = begin });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty,
                new DoubleAnimation(0.94d, 1d, inDur) { EasingFunction = easeOut, BeginTime = begin });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty,
                new DoubleAnimation(0.94d, 1d, inDur) { EasingFunction = easeOut, BeginTime = begin });
            slide.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(48d, 0d, inDur) { EasingFunction = easeOut, BeginTime = begin });

            RefreshLobby();
            Logger.Info("联机：联机大厅已显示");
        }

        private void BtnLoadRetry_Click()
        {
            if (ModLinkSession.IsActive || ModLinkSession.CurrentRole != ModLinkSession.Role.None)
                ModLinkSession.Leave();
            ModMain.Hint("已退出这次联机，请回联机页重新创建或加入", ModMain.HintType.Blue);
            BackToLink();
        }

        #endregion

        #region 大厅

        private void RefreshAll()
        {
            if (!ModLinkSession.IsActive)
            {
                if (!_loadingDone)
                {
                    LabLoadTitle.Text = "当前没有进行中的联机";
                    LabLoadDesc.Text = "先在联机页创建或加入房间，再进入联机大厅。";
                    PanLoadActions.Visibility = Visibility.Visible;
                    BtnLoadRetry.Visibility = Visibility.Collapsed;
                }
                return;
            }
            ModLinkSession.Stage stage = ModLinkSession.CurrentStage;
            if (stage == ModLinkSession.Stage.Ready && !_loadingDone)
            {
                // 已经就绪时（典型场景：大厅早就建好了才点进这一页），把进度直接拉满，
                // 交给 RefreshLoading 走「满格 → 停一拍 → 交叉过渡」这条统一通路。
                // 以前这里直接 Collapsed/Visible 硬切面板，切换动画根本没机会播，
                // 用户看到的就是「界面一下换版」，也就是「没有切换动画」。
                _progress = 100d;
            }
            else if (stage != ModLinkSession.Stage.Ready && _loadingDone)
            {
                _loadingDone = false;
                BackToLoading();
            }
            RefreshLoading();
            RefreshLobby();
        }

        /// <summary>反方向过渡：<see cref="EnterLobby"/> 的反向版（联机被结束 / 重新加载时回到过渡页）。</summary>
        private void BackToLoading()
        {
            var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };
            var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };

            var lobbySlide = new TranslateTransform(0d, 0d);
            PanLobby.RenderTransform = lobbySlide;
            var fadeOut = new DoubleAnimation(1d, 0d, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = easeIn,
                FillBehavior = FillBehavior.Stop,
            };
            fadeOut.Completed += (_, __) =>
            {
                PanLobby.Visibility = Visibility.Collapsed;
                PanLobby.Opacity = 1d;
                PanLobby.RenderTransform = Transform.Identity;
            };
            PanLobby.BeginAnimation(OpacityProperty, fadeOut);
            lobbySlide.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(0d, 24d, TimeSpan.FromMilliseconds(180)) { EasingFunction = easeIn, FillBehavior = FillBehavior.Stop });

            PanLoading.Visibility = Visibility.Visible;
            PanLoading.Opacity = 0d;
            var loadSlide = new TranslateTransform(0d, -24d);
            PanLoading.RenderTransform = loadSlide;
            PanLoading.BeginAnimation(OpacityProperty,
                new DoubleAnimation(0d, 1d, TimeSpan.FromMilliseconds(260)) { EasingFunction = easeOut, BeginTime = TimeSpan.FromMilliseconds(60) });
            loadSlide.BeginAnimation(TranslateTransform.YProperty,
                new DoubleAnimation(-24d, 0d, TimeSpan.FromMilliseconds(280)) { EasingFunction = easeOut, BeginTime = TimeSpan.FromMilliseconds(60) });

            _finishTimer.Stop();
            _finishing = false;
            RectLoadBar.Background = _barBrushDefault;
        }

        private void RefreshLobby()
        {
            ModLinkSession.Stage stage = ModLinkSession.CurrentStage;
            ModLinkSession.Role role = ModLinkSession.CurrentRole;
            bool host = role == ModLinkSession.Role.Host;

            // 房主建房时游戏已经在跑（互通大厅甚至要求先开局域网再建房）：
            // OnGameLaunched 早就过去了，这里补挂端口探测与联机包生成，否则成员永远下不到包
            if (host && stage == ModLinkSession.Stage.Ready)
            {
                ModLinkRuntime.TryPublishPrebuiltPackage();   // 启动前打好的包：进大厅就放给成员
                ModLinkRuntime.EnsureHostReadyForRunningGame();
            }
            else if (stage == ModLinkSession.Stage.Ready)
                _ = ModLinkSession.RefreshHostServerPortAsync();   // 成员：房主后开局域网时补端口

            // 左列变窄后，状态行只放短词，完整状态文案挂到 ToolTip，避免被截成半句
            this.ItemStatus.Title = stage switch
            {
                ModLinkSession.Stage.Ready => "已连接",
                ModLinkSession.Stage.Connecting => "建立网络中",
                ModLinkSession.Stage.Preparing => "准备中",
                ModLinkSession.Stage.Failed => "连接失败",
                _ => "未连接"
            };
            this.ItemStatus.ToolTip = ModLinkSession.StatusText;
            this.ItemStatus.Foreground = stage switch
            {
                ModLinkSession.Stage.Ready => BrushOk,
                ModLinkSession.Stage.Failed => BrushFail,
                ModLinkSession.Stage.Preparing => BrushBusy,
                ModLinkSession.Stage.Connecting => BrushBusy,
                _ => BrushIdle
            };

            string name = string.IsNullOrWhiteSpace(ModLinkSession.LocalDisplayName)
                ? ModLinkScaffold.GetMachineId()
                : ModLinkSession.LocalDisplayName;
            this.ItemIdentity.Title = name;
            this.ItemIdentity.Info = host ? "房主" : "加入者";
            this.ItemRole.Title = host ? "房主（本机）" : "加入者";

            TimeSpan elapsed = ModLinkSession.Elapsed;
            this.ItemDuration.Title = string.Format("{0:00}:{1:00}:{2:00}",
                (int)elapsed.TotalHours, elapsed.Minutes, elapsed.Seconds);

            string room = ModLinkSession.RoomNumber;
            string invite = ModLinkSession.InviteCode ?? "";
            this.ItemCode.Title = string.IsNullOrEmpty(invite) ? "—" : invite;
            this.ItemCode.Info = string.IsNullOrEmpty(room) ? "" : "房间号 " + room;
            this.ItemCode.ToolTip = "大厅编号：发给朋友，对方在联机页「加入房间」里填进来";
            this.ItemHost.Title = string.IsNullOrWhiteSpace(ModLinkSession.HostDisplayName) ? "—" : ModLinkSession.HostDisplayName;
            // 房主自己就是房主，这一行没必要再重复一次
            this.ItemHost.Visibility = host ? Visibility.Collapsed : Visibility.Visible;
            int ping = ModLinkSession.HostPingMs;
            this.ItemPing.Title = host ? "本机" : ping >= 0 ? ping + " ms" : "未上报";
            this.ItemPing.Foreground = PingBrush(ping);
            // 链路类型：全量走公共中继时带宽只有几百 KB/s，是「全程高延迟 + 瞬移回原地」的头号嫌疑
            this.ItemPing.Info = ModLinkSession.LinkPathSummary;
            this.ItemPing.ToolTip = host
                ? "本机与其他成员的联机链路（直连最快；中继受公共节点带宽限制）"
                : "与房主的延迟与链路（直连最快；中继受公共节点带宽限制）";

            this.ItemCopyInvite.Info = string.IsNullOrEmpty(invite) ? "" : invite;
            this.ItemCopyInvite.IsEnabled = !string.IsNullOrEmpty(invite);

            // 连接地址：成员看房主给的本地转发口，房主看自己的直连地址
            string address = "";
            if (!host && ModLinkSession.LocalJoinPort > 0 && stage == ModLinkSession.Stage.Ready)
                address = "127.0.0.1:" + ModLinkSession.LocalJoinPort;
            else if (host)
                address = ModLinkSession.HostDirectAddress;
            _address = address;
            this.ItemCopyAddress.Visibility = string.IsNullOrEmpty(address) ? Visibility.Collapsed : Visibility.Visible;

            RefreshGameCard(host);
            RefreshMembers(host);
        }

        private void RefreshGameCard(bool host)
        {
            if (host)
            {
                this.LabGame.Text = ModLinkRuntime.HasGame
                    ? $"本机游戏：{ModLinkRuntime.InstanceName}" +
                      (ModLinkRuntime.VersionText.Length > 0 ? $"（{ModLinkRuntime.VersionText}）" : "") +
                      (ModLinkRuntime.LanPort > 0 ? $"\n局域网端口 {ModLinkRuntime.LanPort}（{ModLinkRuntime.PortSource}）" : "\n等待开局域网…")
                    : "本机还没有启动游戏。点「去启动游戏」启动后，进入世界选择【对局域网开放】。";
                bool pending = ModLinkRuntime.PendingPort > 0;
                this.PanPendingPort.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
                this.LabPendingPort.Text = pending
                    ? $"探测到端口 {ModLinkRuntime.PendingPort}（{ModLinkRuntime.PendingSource}），还没有向成员开放"
                    : "";
                this.PanNoPack.Visibility = Visibility.Collapsed;
                this.TextManualPort.Visibility = Visibility.Visible;
                this.BtnManualPort.Visibility = Visibility.Visible;

                if (!string.IsNullOrEmpty(ModLinkRuntime.PackagePath) && File.Exists(ModLinkRuntime.PackagePath))
                {
                    FileInfo info = new FileInfo(ModLinkRuntime.PackagePath);
                    string state = ModLinkPack.HostPackageReady ? "已自动分发给成员" : "已生成，正在分发…";
                    this.LabPack.Text = $"联机包：{info.Name}（{info.Length / 1024d / 1024d:0.0} MB）· {state}";
                    this.PanMakePack.Visibility = Visibility.Collapsed;
                }
                else
                {
                    this.LabPack.Text = "联机包：" +
                        (string.IsNullOrEmpty(ModLinkRuntime.PackageState) ? "启动游戏后自动生成" : ModLinkRuntime.PackageState);
                    // 没有自动生成（或生成失败）时给房主一个手动入口
                    this.PanMakePack.Visibility = Visibility.Visible;
                    this.BtnMakePack.IsEnabled = ModLinkRuntime.HasGame;
                    this.LabMakePack.Text = ModLinkRuntime.HasGame
                        ? "联机包还没有生成，可以现在生成"
                        : "启动游戏后才能生成联机包";
                }
            }
            else
            {
                int gamePort = ModLinkSession.GamePort;
                this.LabGame.Text = gamePort > 0
                    ? $"房主游戏：{ModLinkSession.GameInstance}" + (string.IsNullOrEmpty(ModLinkSession.GameVersion) ? "" : $"（{ModLinkSession.GameVersion}）") +
                      $"\n房主端口 {gamePort}（{ModLinkSession.GamePortSource}），进游戏连 127.0.0.1:{ModLinkSession.LocalJoinPort}"
                    : "房主还没有开局域网。等房主进入世界并【对局域网开放】后，这里会显示端口。";
                this.PanPendingPort.Visibility = Visibility.Collapsed;
                this.TextManualPort.Visibility = Visibility.Collapsed;
                this.BtnManualPort.Visibility = Visibility.Collapsed;
                this.PanMakePack.Visibility = Visibility.Collapsed;
                this.PanNoPack.Visibility = Visibility.Visible;
                bool waiting = ModLinkPack.TryGetWaitMessage(out string waitMessage);
                if (waiting)
                {
                    LinkPackInfo pack = ModLinkSession.GetHostPackInfo();
                    this.LabPack.Text = "联机包：" + (pack is not null && !string.IsNullOrEmpty(pack.State)
                        ? pack.State
                        : "等待房主放出联机包…");
                }
                else
                {
                    this.LabPack.Text = "联机包：" + ModLinkPack.MemberPackState +
                        (ModLinkPack.MemberPackPercent >= 0 ? $"（{ModLinkPack.MemberPackPercent}%）" : "") +
                        (ModLinkPack.MemberPackSize > 0 ? $" · {ModLinkPack.MemberPackSize / 1024d / 1024d:0.0} MB" : "");
                }
                this.BtnDownloadPack.IsEnabled = !waiting && !_downloadingPack && !ModLinkPack.HasSyncedPackage;
            }
        }

        #endregion

        #region 成员卡片

        private void RefreshMembers(bool host)
        {
            IReadOnlyList<ModLinkScaffold.PlayerInfo> players = ModLinkSession.Players;
            this.CardMembers.Title = $"大厅成员列表（{players.Count}）";
            this.LabMembersEmpty.Visibility = players.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            // 网络层节点不算成员（否则同一个 CE 玩家会出现「GUID 条目 + 名字条目」两条），
            // 但也不能完全不提：有人只连上 overlay、没握手成功时，这里是唯一的线索。
            int networkOnly = ModLinkSession.NetworkNodeCount - Math.Max(0, players.Count - 1);
            this.LabMemberHint.Text = networkOnly > 0
                ? $"点卡片查看详情 · 另有 {networkOnly} 个节点已连网络但未握手"
                : "点卡片查看详情";

            string signature = string.Join("|", players.Select(p =>
                p.MachineId + ":" + p.PingMs + ":" + (p.State?.GameRunning == true ? 1 : 0) + ":" + (p.State?.HasLinkInstance == true ? 1 : 0)));
            if (signature == _cardSignature)
                return;
            _cardSignature = signature;

            this.PanMemberCards.Children.Clear();
            foreach (ModLinkScaffold.PlayerInfo player in players)
                this.PanMemberCards.Children.Add(BuildMemberCard(player, host));
        }

        private Border BuildMemberCard(ModLinkScaffold.PlayerInfo player, bool host)
        {
            string name = string.IsNullOrWhiteSpace(player.Name) ? player.MachineId : player.Name;
            if (string.IsNullOrWhiteSpace(name))
                name = "未知玩家";
            string machineId = player.MachineId;
            bool isSelf = !string.IsNullOrEmpty(machineId) &&
                          machineId.Equals(ModLinkScaffold.GetMachineId(), StringComparison.OrdinalIgnoreCase);

            Border card = new Border
            {
                Width = 176d,
                Height = 88d,
                Margin = new Thickness(0, 0, 12, 12),
                CornerRadius = new CornerRadius(8d),
                BorderThickness = new Thickness(1d),
                Cursor = Cursors.Hand
            };
            card.SetResourceReference(Border.BackgroundProperty, "ColorBrushCardGlass");
            card.SetResourceReference(Border.BorderBrushProperty, "ColorBrushCardBorder");

            Grid grid = new Grid { Margin = new Thickness(14d, 12d, 14d, 12d) };
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1d, GridUnitType.Star) });

            Grid head = new Grid();
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            TextBlock labName = new TextBlock
            {
                Text = name + (isSelf ? "（我）" : ""),
                FontSize = 13d,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            };
            head.Children.Add(labName);

            Border badge = new Border
            {
                CornerRadius = new CornerRadius(4d),
                Padding = new Thickness(6d, 1d, 6d, 1d),
                VerticalAlignment = VerticalAlignment.Center
            };
            badge.SetResourceReference(Border.BackgroundProperty, player.IsHost ? "ColorBrush6" : "ColorBrushGray7");
            TextBlock badgeText = new TextBlock
            {
                Text = player.IsHost ? "房主" : "成员",
                FontSize = 10d
            };
            badge.Child = badgeText;
            Grid.SetColumn(badge, 1);
            head.Children.Add(badge);
            grid.Children.Add(head);

            TextBlock ping = new TextBlock
            {
                // 延迟只有加入者自己能量（房主看不到经 EasyTier 转发后的来源 IP），
                // 所以 CE 成员没有状态上报时这里就是「未上报」，别再写成「测量中」误导人。
                Text = player.IsHost ? "本机" : player.PingMs >= 0 ? player.PingMs + " ms" : "延迟未上报",
                FontSize = 14d,
                Margin = new Thickness(0d, 6d, 0d, 0d),
                Foreground = PingBrush(player.PingMs)
            };
            Grid.SetRow(ping, 1);
            grid.Children.Add(ping);

            string stateText;
            ModLinkScaffold.MemberState state = player.State;
            if (isSelf)
                state = ModLinkRuntime.BuildMemberState();
            if (state is null)
                stateText = "状态未上报";
            else if (state.GameRunning)
                stateText = state.GamePort > 0 ? "游戏运行中 · 已开局域网" : "游戏运行中 · 未开局域网";
            else if (state.HasLinkInstance)
                stateText = "联机实例已就绪 · 游戏未启动";
            else
                stateText = "游戏未启动 · 无联机实例";
            TextBlock labState = new TextBlock
            {
                Text = stateText,
                FontSize = 10.5d,
                Opacity = 0.62d,
                Margin = new Thickness(0d, 4d, 0d, 0d),
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetRow(labState, 2);
            grid.Children.Add(labState);

            card.Child = grid;
            card.MouseLeftButtonUp += (_, __) => ShowDetail(machineId);
            return card;
        }

        private SolidColorBrush PingBrush(int ping)
        {
            if (ping < 0)
                return BrushIdle;
            if (ping <= 60)
                return BrushOk;
            if (ping <= 150)
                return new SolidColorBrush(Color.FromRgb(0x2E, 0x7C, 0xD7));
            return BrushFail;
        }

        #endregion

        #region 成员详情

        private void ShowDetail(string machineId)
        {
            _detailId = machineId ?? "";
            PanMemberDetail.Visibility = Visibility.Visible;
            CardMembers.Visibility = Visibility.Collapsed;
            RefreshDetail();
        }

        private void CloseDetail()
        {
            _detailId = "";
            PanMemberDetail.Visibility = Visibility.Collapsed;
            CardMembers.Visibility = Visibility.Visible;
        }

        private void RefreshDetail()
        {
            ModLinkScaffold.PlayerInfo player = null;
            foreach (ModLinkScaffold.PlayerInfo item in ModLinkSession.Players)
            {
                if (item.MachineId == _detailId)
                {
                    player = item;
                    break;
                }
            }
            bool isSelf = !string.IsNullOrEmpty(_detailId) &&
                          _detailId.Equals(ModLinkScaffold.GetMachineId(), StringComparison.OrdinalIgnoreCase);
            bool isHost = ModLinkSession.IsHost;
            bool viewerIsHost = isHost;

            string name = player is null ? "未知成员" : string.IsNullOrWhiteSpace(player.Name) ? player.MachineId : player.Name;
            this.LabDetailName.Text = name + (isSelf ? "（本机）" : "");
            this.LabDetailRole.Text = player is null ? "已离开" : player.IsHost ? "房主" : "成员";
            int ping = player?.PingMs ?? -1;
            this.LabDetailPing.Text = isSelf && isHost ? "本机" : ping >= 0 ? ping + " ms" : "未上报";
            this.LabDetailPing.Foreground = PingBrush(ping);

            string ip = player?.RemoteIp ?? "";
            // 经 EasyTier 端口转发进来的成员，房主看到的来源永远是自己的回环地址
            bool isForwarded = !string.IsNullOrEmpty(ip) &&
                               (ip.StartsWith("127.", StringComparison.Ordinal) || ip.Equals("::1", StringComparison.Ordinal));
            this.LabDetailIp.Text = isSelf
                ? "本机（127.0.0.1）"
                : isForwarded ? "经联机模块转发（真实 IP 不可见）"
                : string.IsNullOrEmpty(ip) ? "未上报" : ip;
            this.BtnCopyIp.IsEnabled = !isSelf && !string.IsNullOrEmpty(ip) && !isForwarded;
            this.LabDetailMachine.Text = string.IsNullOrEmpty(_detailId) ? "—" : _detailId;
            this.LabDetailVendor.Text = string.IsNullOrEmpty(player?.Vendor) ? "未上报" : player.Vendor;

            ModLinkScaffold.JoinReport report = viewerIsHost && !string.IsNullOrEmpty(_detailId)
                ? ModLinkSession.GetJoinReport(_detailId)
                : null;
            this.LabDetailReport.Text = report is null ? "还没有进服回报" : report.ToLine();

            ModLinkScaffold.MemberState state = ModLinkRuntime.BuildMemberState();
            if (!isSelf)
                state = ModLinkSession.GetMemberState(_detailId);

            if (state is null)
            {
                this.LabDetailGame.Text = "未上报";
                this.LabDetailInstance.Text = "未知";
            }
            else
            {
                this.LabDetailGame.Text = state.GameRunning
                    ? "运行中｜" + (string.IsNullOrEmpty(state.GameInstance) ? "实例名未上报" : state.GameInstance) +
                      (state.GamePort > 0 ? $"｜端口 {state.GamePort}" : "｜未开局域网")
                    : "未启动";
                this.LabDetailInstance.Text = state.HasLinkInstance
                    ? "有｜" + (string.IsNullOrEmpty(state.LinkInstanceName) ? "名称未上报" : state.LinkInstanceName)
                    : "无";
            }

            RefreshDetailPack(player, state, isSelf, isHost);
            RefreshChart(_detailId, isSelf && isHost);
        }

        private void RefreshDetailPack(ModLinkScaffold.PlayerInfo player, ModLinkScaffold.MemberState state,
            bool isSelf, bool isHost)
        {
            if (isHost)
            {
                // 房主视角：自己看本机生成 / 分发状态，看成员看成员上报的接收状态
                if (isSelf)
                {
                    if (!string.IsNullOrEmpty(ModLinkRuntime.PackagePath) && File.Exists(ModLinkRuntime.PackagePath))
                    {
                        FileInfo info = new FileInfo(ModLinkRuntime.PackagePath);
                        this.LabDetailPack.Text = $"已生成｜{info.Length / 1024d / 1024d:0.0} MB" +
                                                  (ModLinkPack.HostPackageReady ? "｜已分发" : "｜分发中");
                    }
                    else
                    {
                        this.LabDetailPack.Text = string.IsNullOrEmpty(ModLinkRuntime.PackageState) ? "还没生成" : ModLinkRuntime.PackageState;
                    }
                }
                else if (state is null)
                {
                    this.LabDetailPack.Text = "未上报";
                }
                else
                {
                    this.LabDetailPack.Text = (string.IsNullOrEmpty(state.PackState) ? "未开始" : state.PackState) +
                                              (state.PackPercent >= 0 ? $"｜{state.PackPercent}%" : "") +
                                              (state.PackSize > 0 ? $"｜{state.PackSize / 1024d / 1024d:0.0} MB" : "");
                }
            }
            else
            {
                LinkPackInfo info = ModLinkSession.GetHostPackInfo();
                this.LabDetailPack.Text = info is null
                    ? "由房主控制，不对外提供"
                    : info.Available
                        ? $"可下载｜{info.Size / 1024d / 1024d:0.0} MB"
                        : "房主还没放出";
            }
        }

        private void RefreshChart(string machineId, bool selfHost)
        {
            List<int> values = _pingHistory.TryGetValue(machineId ?? "", out List<int> found) ? found : null;
            if (selfHost || values is null || values.Count < 2)
            {
                this.LinePing.Points = new PointCollection();
                this.LabChartEmpty.Visibility = Visibility.Visible;
                this.LabChartEmpty.Text = selfHost ? "本机是房主，房主侧没有对自己的延迟采样" : "还没有延迟采样";
                return;
            }
            this.LabChartEmpty.Visibility = Visibility.Collapsed;
            double width = Math.Max(200d, PanChart.ActualWidth);
            double height = 110d;
            PointCollection points = new PointCollection();
            int count = values.Count;
            for (int i = 0; i < count; i++)
            {
                double x = count == 1 ? 0d : width * i / (count - 1);
                double y = height - Math.Min(300d, values[i]) / 300d * 100d;
                points.Add(new Point(x, y));
            }
            this.LinePing.Points = points;
        }

        /// <summary>每 2 秒给成员列表采一次延迟样（成员详情里的折线图用它）。</summary>
        private void SamplePings()
        {
            DateTime now = DateTime.Now;
            foreach (ModLinkScaffold.PlayerInfo player in ModLinkSession.Players)
            {
                if (string.IsNullOrEmpty(player.MachineId) || player.PingMs < 0)
                    continue;
                if (_pingSampleAt.TryGetValue(player.MachineId, out DateTime last) && (now - last).TotalSeconds < 2d)
                    continue;
                _pingSampleAt[player.MachineId] = now;
                if (!_pingHistory.TryGetValue(player.MachineId, out List<int> list))
                {
                    list = new List<int>();
                    _pingHistory[player.MachineId] = list;
                }
                list.Add(player.PingMs);
                if (list.Count > 60)
                    list.RemoveAt(0);
            }
        }

        #endregion

        #region 操作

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

        private void ManualPort()
        {
            string raw = (this.TextManualPort.Text ?? "").Trim();
            if (!int.TryParse(raw, out int port) || port <= 0 || port > 65535)
            {
                ModMain.Hint("端口需要是 1-65535 之间的数字", ModMain.HintType.Red);
                return;
            }
            ModLinkRuntime.SetManualPort(port);
            ModMain.Hint("已把端口 " + port + " 发布给大厅成员", ModMain.HintType.Green);
            RefreshAll();
        }

        private void DownloadPack()
        {
            if (ModLinkSession.IsHost || _downloadingPack)
                return;
            if (ModLinkPack.IsSyncing)
            {
                ModMain.Hint("联机包正在下载或导入，请稍候", ModMain.HintType.Blue);
                return;
            }
            if (ModLinkPack.HasSyncedPackage)
            {
                ModMain.Hint("联机包已经下载并导入，无需重复下载；可在「使用以前的联机游戏实例」里选择它", ModMain.HintType.Blue);
                RefreshAll();
                return;
            }
            if (ModLinkPack.TryGetWaitMessage(out string wait))
            {
                ModMain.Hint(wait, ModMain.HintType.Blue);
                RefreshAll();
                return;
            }
            _downloadingPack = true;
            this.BtnDownloadPack.IsEnabled = false;
            Progress<double> progress = new Progress<double>(value =>
            {
                this.LabPack.Text = $"联机包：正在下载 {value * 100:0.0}%";
                this.LabDetailPack.Text = $"正在整包下载：{value * 100:0.0}%";
            });
            _ = Task.Run(async () =>
            {
                try
                {
                    await ModLinkPack.DownloadAndImportAsync(progress, text =>
                    {
                        ModBase.RunInUi(() =>
                        {
                            this.LabPack.Text = "联机包：" + text;
                            this.LabDetailPack.Text = text;
                        });
                    }).ConfigureAwait(false);
                    ModBase.RunInUi(() =>
                    {
                        ModMain.Hint("联机包已交给导入流程，装完会在「版本选择 → 联机实例」里出现", ModMain.HintType.Green);
                    });
                }
                catch (ModLinkPack.HostPackNotReadyException ex)
                {
                    Logger.Info("联机：等待房主放出联机包：" + ex.Message);
                    ModBase.RunInUi(() => ModMain.Hint(ex.Message, ModMain.HintType.Blue));
                }
                catch (ModLinkPack.PackSyncBusyException ex)
                {
                    ModBase.RunInUi(() => ModMain.Hint(ex.Message, ModMain.HintType.Blue));
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "联机：下载联机包失败");
                    ModBase.RunInUi(() => ModMain.Hint("下载联机包失败：" + ex.Message, ModMain.HintType.Red));
                }
                finally
                {
                    ModBase.RunInUi(() =>
                    {
                        _downloadingPack = false;
                        RefreshAll();
                    });
                }
            });
        }

        private void ImportLocalPack()
        {
            string path = Dialogs.SelectFile("选择联机导入包", false, filter: new[]
            {
                (new[] { "pcln", "zip" }, "联机导入包 (*.pcln)")
            }).FirstOrDefault();
            if (string.IsNullOrEmpty(path))
                return;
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

        private void LeaveRoom()
        {
            if (ModLinkSession.CurrentRole == ModLinkSession.Role.None)
            {
                BackToLink();
                return;
            }
            int result = ModMain.MyMsgBox(
                "确定要退出联机房间吗？\n房主退出会解散房间，成员会被断开。",
                "退出联机房间", Button1: "退出", Button2: "取消", IsWarn: true);
            if (result != 1)
                return;
            ModLinkSession.Leave();
            ModMain.Hint("已退出联机房间", ModMain.HintType.Green);
            BackToLink();
        }

        private void BackToLink() => NavTo(FormMain.PageType.Link);

        private void NavTo(FormMain.PageType page)
        {
            try
            {
                ModMain.FrmMain?.PageChange((FormMain.PageStackData)page);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "联机：切换页面失败");
            }
        }

        #endregion

        private double _progress;

        /// <summary>过渡页进度（0-100），由阶段推进；仅供 <see cref="RefreshLoading"/> 平滑逼近。</summary>
        private double Progress
        {
            get => _progress;
            set => _progress = value;
        }
    }
}
