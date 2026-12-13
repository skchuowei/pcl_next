using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MeloongCore;
using MeloongCore.Extensions;
using MeloongCore.Wpf;
using Newtonsoft.Json.Linq;
using PCL.Download;
using PCL.Download.Servers;
using PCLCS;

namespace PCL
{
    /// <summary>
    /// 服务端下载页。
    /// 两步：① 按 Minecraft 版本选实例（版式与原版游戏下载页一致）→ ② 进入该版本的服务端加载器安装。
    /// 加载器选择沿用原版游戏下载页（PageDownloadInstall）的卡片式折叠列表，图标改用各项目官网 Logo。
    /// </summary>
    public partial class PageDownloadServer
    {
        private static readonly ServerCoreKind[] CoreKinds =
        {
            ServerCoreKind.Vanilla,
            ServerCoreKind.Paper,
            ServerCoreKind.Purpur,
            ServerCoreKind.Fabric,
            ServerCoreKind.Forge,
            ServerCoreKind.NeoForge
        };

        private readonly ServerCoreCatalog _catalog;
        private readonly ModLoader.LoaderCombo<string> _installCombo;
        private readonly ModNet.LoaderDownload _downloadLoader;
        private string? _root;
        private ServerCoreChoice? _pendingChoice;
        private ServerCorePlan? _pendingPlan;
        private string? _pendingTarget;
        private bool _versionsLoading;
        private bool _versionsLoaded;
        private int _buildLoadToken;

        // 下载阶段的进度桥：下载在后台跑，但界面已经跳到配置向导，
        // 所以要把组合加载器的进度转发到那个页面上，否则用户看不到任何进度。
        private System.Threading.CancellationTokenSource? _progressBridge;
        private volatile string? _installPhaseText;

        // 当前选择：Minecraft 版本 / 核心 / 构建（Vanilla 没有构建，_selectedBuild 为 null）。
        private string? _selectedVersion;
        private ServerCoreKind _selectedCore = ServerCoreKind.Vanilla;
        private string? _selectedBuild;
        private bool _inLoaderStep;

        public PageDownloadServer()
        {
            InitializeComponent();

            var sourceMode = (McVersionSourceMode)Math.Clamp(Settings.Get<int>("ToolDownloadVersion"), 0, 2);
            _catalog = new ServerCoreCatalog(manifestMode: sourceMode);

            var roots = ModServerRegistry.GetRoots();
            if (roots.Count > 0)
            {
                _root = roots[0].Path;
                LabRoot.Text = _root;
                BtnOpenRoot.IsEnabled = true;
            }

            var resolveTask = new ModLoader.LoaderTask<string, ServerCorePlan>("解析服务端信息", task =>
            {
                if (_pendingChoice is null) throw new ServerCoreException("尚未选择服务端类型");
                task.Output = _catalog.Resolve(_pendingChoice, task.Input);
            })
            { ProgressWeight = 1d };

            var prepareTask = new ModLoader.LoaderTask<ServerCorePlan, List<ModNet.NetFile>>("准备下载列表", task =>
            {
                _pendingPlan = task.Input;
                task.Output = task.Input.Files.Select(file => new ModNet.NetFile(
                    file.Sources,
                    file.LocalPath,
                    new FileChecker
                    {
                        ActualSize = file.Size,
                        Hash = file.Sha1 ?? file.Sha256
                    })).ToList();
                // LoaderDownload 不会自动接收上一个任务的输出，必须显式把文件队列交给它；
                // 否则它会以空队列启动并立刻判定“下载未完成”。
                _downloadLoader.Files = new System.Collections.Concurrent.ConcurrentQueue<ModNet.NetFile>(task.Output);
            })
            { ProgressWeight = 0.3d };

            _downloadLoader = new ModNet.LoaderDownload("下载服务端文件", new List<ModNet.NetFile>())
            { ProgressWeight = 12d };

            var finishTask = new ModLoader.LoaderTask<List<ModNet.NetFile>, string>("写入服务器配置", task =>
            {
                var plan = _pendingPlan ?? throw new ServerCoreException("安装计划丢失");
                var target = _pendingTarget ?? plan.TargetDirectory;

                // 下载加载器在复用同一个 LoaderCombo 时可能保留上一次的 Finished 状态，
                // 导致任务被直接跳过；这里以磁盘结果为准，避免把「没有 jar」当成下载成功。
                foreach (var file in plan.Files)
                {
                    var info = new FileInfo(file.LocalPath);
                    if (!info.Exists || info.Length <= 0)
                        throw new ServerCoreException(
                            $"服务端文件下载未完成：{Path.GetFileName(file.LocalPath)} 不存在或为空，请重试下载");
                }

                // Forge / NeoForge：先跑安装器，最终启动入口由磁盘产物决定（run.bat 或 forge-*.jar）
                var jarName = plan.JarName;
                if (plan.Installer is not null)
                {
                    var java = ResolveInstallerJava(plan.Choice.MinecraftVersion);
                    Logger.Info($"运行 {plan.Choice.Kind} 服务端安装器：{java} {plan.Installer.InstallerFileName} --installServer");
                    // 安装器要联网拉依赖，耗时与网络强相关（NeoForge 首次常见 1–3 分钟）。
                    // 期间没有任何可量化的进度回调，这里平滑推进百分比并换掉提示文案，
                    // 否则用户只会看到百分比卡死、以为程序挂了。
                    ModBase.RunInUi(() => Load.Text = "准备安装器依赖");
                    _installPhaseText = "正在下载服务端安装器依赖";
                    using var pulseCts = new System.Threading.CancellationTokenSource();
                    var pulse = new System.Threading.Thread(() =>
                    {
                        // 预下载依赖阶段有真实进度（见下面的回调）；进入安装器进程后没有可量化进度，
                        // 这里只在那之后缓慢逼近 96%，避免进度条看起来卡死。
                        while (!pulseCts.Token.WaitHandle.WaitOne(800))
                        {
                            var current = task.Progress;
                            if (current < 0.78d) continue;
                            task.Progress = Math.Min(0.96d, current + (0.96d - current) * 0.05d + 0.002d);
                        }
                    })
                    { IsBackground = true };
                    pulse.Start();
                    ServerInstallResult installed;
                    try
                    {
                        installed = ForgelikeServerInstaller.Install(java, target, plan.Installer,
                            line => Logger.Info("[服务端安装器] " + line),
                            (done, total, name) =>
                            {
                                var safeTotal = Math.Max(1, total);
                                task.Progress = 0.02d + 0.75d * done / safeTotal;
                                _installPhaseText = done >= safeTotal
                                    ? "正在运行服务端安装器（可能需要 1–3 分钟）"
                                    : $"正在下载安装器依赖 {done}/{safeTotal}";
                                ModBase.RunInUi(() => Load.Text = $"下载安装器依赖 {done}/{safeTotal}");
                                Logger.Info($"[服务端安装器] 依赖 {done}/{safeTotal}：{name}");
                            });
                    }
                    finally
                    {
                        pulseCts.Cancel();
                        task.Progress = 1d;
                        ModBase.RunInUi(() => Load.Text = "正在准备服务端");
                    }
                    jarName = installed.JarName;
                    Logger.Info($"服务端安装器完成，启动入口：{jarName}");
                }

                var settings = new ServerLaunchSettings
                {
                    MemoryMinMb = 1024,
                    MemoryMaxMb = 4096,
                    Port = 25565,
                    Motd = $"{plan.DisplayName} Server"
                };
                ServerLayout.EnsureServerProperties(target, settings);
                ServerLayout.WriteEula(target, false);
                ServerLayout.WriteStartScripts(target, jarName, settings);

                var metadata = new ModServerMetadata
                {
                    Name = PathUtils.GetLastPart(target),
                    CoreKind = plan.Choice.Kind,
                    MinecraftVersion = plan.Choice.MinecraftVersion,
                    LoaderVersion = plan.Choice.LoaderVersion,
                    Build = plan.Choice.Build,
                    Jar = jarName,
                    Port = 25565,
                    MemoryMinMb = 1024,
                    MemoryMaxMb = 4096,
                    CreatedAt = DateTimeOffset.Now,
                    Initialized = false,
                    EulaAccepted = false
                };
                ModServerMetadata.Save(target, metadata);
                task.Output = target;
            })
            // 安装器运行时间与网络强相关，权重按「预计秒数」给足，
            // 否则整体进度会停在个位数百分比，看起来像卡死。
            { ProgressWeight = 90d };

            _installCombo = new ModLoader.LoaderCombo<string>("安装服务端", [resolveTask, prepareTask, _downloadLoader, finishTask]);
            PageLoaderInit(Load, PanLoad, PanBack, null, _installCombo, OnInstallFinished, AutoRun: false);

            BtnRoot.Click += (_, _) => SelectRoot();
            BtnInstall.Click += (_, _) => StartInstall();
            DisabledPageAnimControls.Add(BtnInstall); // 同原版游戏下载页：按钮由步骤单独控制
            BtnInstall.Show = false; // 第一步没有可安装对象，进入加载器步骤再显示
            BtnRefresh.Click += (_, _) => ReloadVersions(true);
            BtnOpenRoot.Click += (_, _) => OpenRoot();
            BtnBackToVersions.Click += (_, _) => ExitLoaderStep();
            // 原版卡片没有构建列表，点整张卡片就等于「不添加加载器」
            CardVanilla.MouseLeftButtonUp += (_, _) => SelectVersion(ServerCoreKind.Vanilla, null);
            Loaded += (_, _) =>
            {
                if (_versionsLoaded) return;
                _versionsLoaded = true;
                ReloadVersions(false);
            };
            RefreshCoreCards();
        }

        /// <summary>侧栏刷新按钮调用。</summary>
        public void ReloadFromOutside()
        {
            _versionsLoaded = true;
            ReloadVersions(true);
        }

        private void SelectRoot()
        {
            var folder = Dialogs.SelectFolder("选择服务器安装根目录", false).FirstOrDefault();
            if (folder is null) return;
            _root = PathUtils.AddSlashSuffix(folder);
            LabRoot.Text = _root;
            BtnOpenRoot.IsEnabled = true;
            UpdateSelectedVersionInfo();
        }

        private void OpenRoot()
        {
            if (string.IsNullOrEmpty(_root) || !Directory.Exists(_root)) return;
            ModBase.StartProcess(new ProcessStartInfo { FileName = _root, UseShellExecute = true });
        }

        #region 第一步：按 Minecraft 版本选实例

        /// <summary>重新拉取版本清单并重绘版本卡片（与原版游戏下载页同源：DlClientListLoader）。</summary>
        private void ReloadVersions(bool force)
        {
            if (_versionsLoading) return;
            _versionsLoading = true;
            BtnRefresh.IsEnabled = false;
            HintVersion.Visibility = Visibility.Collapsed;

            var work = Task.Run(() =>
            {
                ModDownload.DlClientListLoader.WaitForExit(IsForceRestart: force);
                return ModDownload.DlClientListLoader.Output.Value;
            });
            work.ContinueWith(task => ModBase.RunInUi(() =>
            {
                _versionsLoading = false;
                BtnRefresh.IsEnabled = true;
                if (task.IsFaulted || task.Result is null)
                {
                    HintVersion.Text = "获取版本列表失败：" + (task.Exception?.GetBaseException().Message ?? "未知错误");
                    HintVersion.Visibility = Visibility.Visible;
                    return;
                }
                BuildVersionCards(task.Result);
                if (_inLoaderStep)
                    LoadBuilds();
            }));
        }

        private static DateTime ReleaseTimeOf(JObject entry)
        {
            var token = entry["releaseTime"];
            if (token is null || token.Type == JTokenType.Null) return default;
            try { return token.Value<DateTime>(); } catch { return default; }
        }

        private static string ReleaseTimeText(JObject entry)
            => ReleaseTimeOf(entry).ToString("yyyy'/'MM'/'dd HH':'mm");

        private void BuildVersionCards(JObject manifest)
        {
            try
            {
                var versions = manifest["versions"] as JArray;
                if (versions is null || versions.Count == 0)
                {
                    PanVersionCards.Children.Clear();
                    HintVersion.Text = "版本清单为空，请点右上角刷新重试。";
                    HintVersion.Visibility = Visibility.Visible;
                    return;
                }

                var releases = new List<JObject>();
                var snapshots = new List<JObject>();
                var legacy = new List<JObject>();
                foreach (var token in versions)
                {
                    if (token is not JObject entry) continue;
                    if (string.IsNullOrWhiteSpace(entry["id"]?.ToString())) continue;
                    var clone = (JObject)entry.DeepClone();
                    switch (clone["type"]?.ToString())
                    {
                        case "release":
                            releases.Add(clone);
                            break;
                        case "snapshot":
                            snapshots.Add(clone);
                            break;
                        default:
                            legacy.Add(clone); // 远古版（old_alpha / old_beta）等
                            break;
                    }
                }
                foreach (var group in new[] { releases, snapshots, legacy })
                    group.Sort((a, b) => ReleaseTimeOf(b).CompareTo(ReleaseTimeOf(a)));

                PanVersionCards.Children.Clear();
                if (releases.Count > 0)
                {
                    var pinned = new List<JObject>();
                    var latest = (JObject)releases[0].DeepClone();
                    latest["lore"] = "最新正式版，发布于 " + ReleaseTimeText(latest);
                    pinned.Add(latest);
                    if (snapshots.Count > 0 && ReleaseTimeOf(snapshots[0]) > ReleaseTimeOf(releases[0]))
                    {
                        var snapshot = (JObject)snapshots[0].DeepClone();
                        snapshot["lore"] = "最新预览版，发布于 " + ReleaseTimeText(snapshot);
                        pinned.Add(snapshot);
                    }
                    PanVersionCards.Children.Add(BuildVersionCard("最新版本", pinned, expanded: true));
                    PanVersionCards.Children.Add(BuildVersionCard("正式版", releases, expanded: true));
                }
                if (snapshots.Count > 0)
                    PanVersionCards.Children.Add(BuildVersionCard("预览版", snapshots, expanded: false));
                if (legacy.Count > 0)
                    PanVersionCards.Children.Add(BuildVersionCard("远古版", legacy, expanded: false));
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "绘制服务端版本列表失败");
                HintVersion.Text = "绘制版本列表失败：" + ex.Message;
                HintVersion.Visibility = Visibility.Visible;
            }
        }

        private MyCard BuildVersionCard(string title, List<JObject> entries, bool expanded)
        {
            var card = new MyCard { Title = title, Margin = new Thickness(0d, 0d, 0d, 12d) };
            var panel = new StackPanel
            {
                Margin = new Thickness(20d, MyCard.SwapedHeight, 18d, 0d),
                VerticalAlignment = VerticalAlignment.Top,
                RenderTransform = new System.Windows.Media.TranslateTransform(0d, 0d)
            };
            card.Children.Add(panel);
            card.SwapControl = panel;
            // 服务端页不需要客户端那套右键菜单（下载客户端 / 下载服务端），只保留点击进入加载器选择
            card.SetContentBuilder(entries, entry => ModDownloadLib.McDownloadListItem(entry, VersionRow_Click, false, IsMenuEnabled: false));
            card.BuildContent();
            card.IsSwapped = !expanded; // IsSwapped = 折叠
            return card;
        }

        private void VersionRow_Click(object sender, MouseButtonEventArgs e)
        {
            if (sender is not MyListItem item) return;
            var version = item.Title;
            if (string.IsNullOrWhiteSpace(version)) return;
            EnterLoaderStep(version, item.Logo);
        }

        #endregion

        #region 两步切换

        private void UpdateSelectedVersionInfo()
        {
            LabSelectedVersionInfo.Text = string.IsNullOrEmpty(_root)
                ? "尚未选择安装位置，请先返回版本列表选择根目录"
                : "安装到 " + _root;
        }

        /// <summary>点某个版本 → 进入该版本的加载器安装步骤。</summary>
        private void EnterLoaderStep(string version, string logo)
        {
            if (_inLoaderStep && string.Equals(version, _selectedVersion, StringComparison.Ordinal))
                return;

            _selectedVersion = version;
            _selectedCore = ServerCoreKind.Vanilla;
            _selectedBuild = null;
            _inLoaderStep = true;

            LabSelectedVersion.Text = "Minecraft " + version;
            if (!string.IsNullOrEmpty(logo))
                ImgSelectedVersion.Source = logo;
            UpdateSelectedVersionInfo();

            PanVersion.IsHitTestVisible = false;
            PanLoaderStep.Visibility = Visibility.Visible;
            PanLoaderStep.IsHitTestVisible = true;
            PanBack.ScrollToHome();

            DisabledPageAnimControls.Remove(BtnInstall);
            BtnInstall.Show = true;

            ModAnimation.AniStart(new[]
            {
                ModAnimation.AaOpacity(PanVersion, -PanVersion.Opacity, 70, 10),
                ModAnimation.AaTranslateX(PanVersion, -50d - ((System.Windows.Media.TranslateTransform)PanVersion.RenderTransform).X, 90, 10),
                ModAnimation.AaCode(() =>
                {
                    PanBack.ScrollToHome();
                    PanVersion.Visibility = Visibility.Collapsed;
                }, After: true),
                ModAnimation.AaOpacity(PanLoaderStep, 1d - PanLoaderStep.Opacity, 70, 100),
                ModAnimation.AaTranslateX(PanLoaderStep, -((System.Windows.Media.TranslateTransform)PanLoaderStep.RenderTransform).X, 160, 100, Ease: new ModAnimation.AniEaseOutFluent(ModAnimation.AniEasePower.ExtraStrong)),
                ModAnimation.AaCode(() => PanBack.IsHitTestVisible = true, After: true)
            }, "FrmDownloadServer StepSwitch", true);

            LoadBuilds();
        }

        /// <summary>返回版本列表（不重新拉清单，保留滚动位置）。</summary>
        private void ExitLoaderStep()
        {
            if (!_inLoaderStep) return;
            _inLoaderStep = false;

            DisabledPageAnimControls.Add(BtnInstall);
            BtnInstall.Show = false;

            PanVersion.Visibility = Visibility.Visible;
            PanVersion.IsHitTestVisible = true;
            PanLoaderStep.IsHitTestVisible = false;
            PanBack.IsHitTestVisible = false;
            PanBack.ScrollToHome();

            ModAnimation.AniStart(new[]
            {
                ModAnimation.AaOpacity(PanLoaderStep, -PanLoaderStep.Opacity, 70, 10),
                ModAnimation.AaTranslateX(PanLoaderStep, 50d - ((System.Windows.Media.TranslateTransform)PanLoaderStep.RenderTransform).X, 90, 10),
                ModAnimation.AaCode(() => PanBack.ScrollToHome(), After: true),
                ModAnimation.AaOpacity(PanVersion, 1d - PanVersion.Opacity, 70, 100),
                ModAnimation.AaTranslateX(PanVersion, -((System.Windows.Media.TranslateTransform)PanVersion.RenderTransform).X, 160, 100, Ease: new ModAnimation.AniEaseOutFluent(ModAnimation.AniEasePower.ExtraStrong)),
                ModAnimation.AaCode(() =>
                {
                    PanLoaderStep.Visibility = Visibility.Collapsed;
                    PanBack.IsHitTestVisible = true;
                }, After: true)
            }, "FrmDownloadServer StepSwitch");
        }

        #endregion

        #region 第二步：加载器安装

        private StackPanel? PanelFor(ServerCoreKind kind) => kind switch
        {
            ServerCoreKind.Vanilla => null, // 原版没有构建列表：什么都不加就是原版
            ServerCoreKind.Paper => PanPaper,
            ServerCoreKind.Purpur => PanPurpur,
            ServerCoreKind.Fabric => PanFabric,
            ServerCoreKind.Forge => PanForge,
            ServerCoreKind.NeoForge => PanNeoForge,
            _ => null
        };

        private MyCard? CardFor(ServerCoreKind kind) => kind switch
        {
            ServerCoreKind.Vanilla => CardVanilla,
            ServerCoreKind.Paper => CardPaper,
            ServerCoreKind.Purpur => CardPurpur,
            ServerCoreKind.Fabric => CardFabric,
            ServerCoreKind.Forge => CardForge,
            ServerCoreKind.NeoForge => CardNeoForge,
            _ => null
        };

        private TextBlock? LabelFor(ServerCoreKind kind) => kind switch
        {
            ServerCoreKind.Vanilla => LabVanilla,
            ServerCoreKind.Paper => LabPaper,
            ServerCoreKind.Purpur => LabPurpur,
            ServerCoreKind.Fabric => LabFabric,
            ServerCoreKind.Forge => LabForge,
            ServerCoreKind.NeoForge => LabNeoForge,
            _ => null
        };

        /// <summary>加载器图标：一律取各项目官网 Logo，原版才用草方块。</summary>
        private static string LogoFor(ServerCoreKind kind) => ModBase.PathImage + (kind switch
        {
            ServerCoreKind.Vanilla => "Blocks/Grass.png",
            ServerCoreKind.Paper => "Logos/Paper.png",
            ServerCoreKind.Purpur => "Logos/Purpur.png",
            ServerCoreKind.Fabric => "Logos/Fabric.png",
            ServerCoreKind.Forge => "Blocks/Anvil.png", // 与客户端加载器安装页同一套图标
            ServerCoreKind.NeoForge => "Blocks/NeoForge.png",
            _ => "Blocks/Grass.png"
        });

        /// <summary>
        /// 选一个主版本足够的 Java 来跑安装器；列表为空时回退到 PATH 里的 java。
        /// </summary>
        private static string ResolveInstallerJava(string minecraftVersion)
        {
            var required = ServerCoreCatalog.RequiredJavaMajor(minecraftVersion);
            try
            {
                var pick = Configs.JavaList.Get()
                    .Where(j => j.Version is not null && j.Version.Major >= required)
                    .OrderBy(j => j.Version!.Major)
                    .FirstOrDefault();
                if (pick is not null && File.Exists(pick.JavaExePath)) return pick.JavaExePath;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "读取 Java 列表失败，安装器回退到 PATH 中的 java");
            }
            return "java";
        }

        /// <summary>卡片当前状态：加载中 / 可选择 / 与当前 MC 版本不兼容（灰色不可点）。</summary>
        private enum CoreCardState
        {
            Loading,
            Ready,
            Incompatible
        }

        private readonly Dictionary<ServerCoreKind, CoreCardState> _coreStates = new();

        private static TextBlock BuildPlaceholder(string text, double opacity = 0.55)
            => new()
            {
                Text = text,
                Opacity = opacity,
                FontSize = 12,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(6, 6, 0, 6)
            };

        /// <summary>把核心卡片刷成「加载中 / 可点 / 不兼容」三种外观。</summary>
        private void RefreshCoreCards()
        {
            var version = _selectedVersion ?? "";
            foreach (var kind in CoreKinds)
            {
                var card = CardFor(kind);
                var lab = LabelFor(kind);
                if (card is null || lab is null) continue;

                var state = _coreStates.GetValueOrDefault(kind, CoreCardState.Ready);
                var selected = kind == _selectedCore && state == CoreCardState.Ready;
                switch (state)
                {
                    case CoreCardState.Loading:
                        lab.Text = "正在加载…";
                        break;
                    case CoreCardState.Incompatible:
                        lab.Text = $"与 {version} 不兼容";
                        if (!card.IsSwapped && card.CanSwap) card.IsSwapped = true;
                        break;
                    default:
                        lab.Text = kind switch
                        {
                            ServerCoreKind.Vanilla => selected ? "已选择 · 原版" : "不添加加载器",
                            _ => selected
                                ? "已选择 · " + (string.IsNullOrEmpty(_selectedBuild) ? "默认" : _selectedBuild)
                                : "可以添加"
                        };
                        break;
                }

                // 加载中与不兼容都是灰色且不可点；完成后自动恢复可点状态
                var clickable = state == CoreCardState.Ready;
                card.Opacity = clickable ? 1d : 0.45d;
                card.IsHitTestVisible = clickable;
                lab.SetResourceReference(TextBlock.ForegroundProperty,
                    selected ? "ColorBrush2" : "ColorBrushGray4");
            }
        }

        /// <summary>加载 / 刷新每个核心在当前 MC 版本下的可选构建（或加载器版本）。</summary>
        private void LoadBuilds()
        {
            var token = ++_buildLoadToken;
            var version = _selectedVersion;

            // 先统一置为「正在加载」：展开卡片会看到灰色提示，而不是先空白再突然出现
            foreach (var kind in CoreKinds)
            {
                if (kind == ServerCoreKind.Vanilla)
                {
                    _coreStates[kind] = CoreCardState.Ready;
                    continue;
                }
                _coreStates[kind] = CoreCardState.Loading;
                var panel = PanelFor(kind);
                if (panel is null) continue;
                panel.Children.Clear();
                panel.Children.Add(BuildPlaceholder("正在加载版本列表…"));
            }
            RefreshCoreCards();

            if (string.IsNullOrEmpty(version))
                return;

            // 5 个核心各自独立请求：并行发起、谁先回来谁先填。
            // 之前是在一个 Task 里 for 循环串行请求，5 次网络往返（每次最多等 30s）叠加，
            // 任一个慢就整排一直挂着「正在加载」；现在总耗时约等于最慢的那一个。
            var pending = 0;
            var collected = new Dictionary<ServerCoreKind, IReadOnlyList<ServerCoreVersionOption>>();
            foreach (var kind in CoreKinds)
            {
                if (kind == ServerCoreKind.Vanilla) continue;
                pending++;
                var current = kind;
                Task.Run(() => _catalog.GetBuilds(current, version))
                    .ContinueWith(task => ModBase.RunInUi(() =>
                    {
                        if (token != _buildLoadToken) return; // 版本已经换了，丢弃这批结果
                        if (task.IsFaulted)
                            Logger.Warn(task.Exception, $"获取 {current} 服务端版本列表失败");
                        var options = task.IsFaulted || task.IsCanceled
                            ? new List<ServerCoreVersionOption>()
                            : task.Result;
                        collected[current] = options;
                        ApplyCoreBuilds(current, options);
                        if (--pending == 0)
                            SettleCoreSelection(collected);
                    }));
            }
        }

        /// <summary>把某个核心的构建列表填进它的卡片，并单独刷新这张卡片的状态。</summary>
        private void ApplyCoreBuilds(ServerCoreKind kind, IReadOnlyList<ServerCoreVersionOption> options)
        {
            var panel = PanelFor(kind);
            if (panel is null) return;
            panel.Children.Clear();
            if (options.Count == 0)
            {
                // 官网没有这个 MC 版本的构建 → 与当前版本不兼容，变灰
                _coreStates[kind] = CoreCardState.Incompatible;
                panel.Children.Add(BuildPlaceholder($"当前版本没有可用的 {kind} 服务端"));
                RefreshCoreCards();
                return;
            }
            _coreStates[kind] = CoreCardState.Ready;
            var defaultOption = options.FirstOrDefault(o => o.IsDefault) ?? options[0];
            // 最新 / 推荐置顶，与 NeoForge 卡片一致
            panel.Children.Add(BuildVersionItem(kind, defaultOption, "最新 · 推荐"));
            panel.Children.Add(new TextBlock
            {
                Text = "全部版本 (" + options.Count + ")",
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(6, 13, 0, 4),
                Opacity = 0.7,
                FontSize = 12
            });
            foreach (var option in options)
                panel.Children.Add(BuildVersionItem(kind, option, option.IsDefault ? "推荐" : ""));
            RefreshCoreCards();
        }

        /// <summary>全部核心都回来后再校正选择：选中的核心不兼容就回落原版，没选构建就补默认构建。</summary>
        private void SettleCoreSelection(Dictionary<ServerCoreKind, IReadOnlyList<ServerCoreVersionOption>> result)
        {
            if (_coreStates.GetValueOrDefault(_selectedCore, CoreCardState.Ready) != CoreCardState.Ready)
            {
                _selectedCore = ServerCoreKind.Vanilla;
                _selectedBuild = null;
            }
            else if (_selectedCore != ServerCoreKind.Vanilla &&
                     string.IsNullOrEmpty(_selectedBuild) &&
                     result.GetValueOrDefault(_selectedCore) is { Count: > 0 } current)
            {
                _selectedBuild = (current.FirstOrDefault(o => o.IsDefault) ?? current[0]).Id;
            }
            RefreshCoreCards();
        }

        private MyListItem BuildVersionItem(ServerCoreKind kind, ServerCoreVersionOption option, string info)
        {
            var item = new MyListItem
            {
                Title = option.DisplayName,
                Info = info,
                Height = 42d,
                Type = MyListItem.CheckType.Clickable,
                Tag = (kind, option.Id),
                Logo = LogoFor(kind)
            };
            item.Click += (_, _) => SelectVersion(kind, option.Id);
            return item;
        }

        private void SelectVersion(ServerCoreKind kind, string? build)
        {
            if (_coreStates.GetValueOrDefault(kind, CoreCardState.Ready) != CoreCardState.Ready) return;
            _selectedCore = kind;
            _selectedBuild = kind == ServerCoreKind.Vanilla ? null : build;
            var card = CardFor(kind);
            if (card is not null && card.CanSwap && !card.IsSwapped) card.IsSwapped = true;
            RefreshCoreCards();
        }

        private void StartInstall()
        {
            if (_installCombo.State == ModBase.LoadState.Loading) return;
            if (string.IsNullOrWhiteSpace(_root))
            {
                ModMain.Hint("请先选择服务器安装根目录！", ModMain.HintType.Red);
                return;
            }
            var version = _selectedVersion;
            if (string.IsNullOrEmpty(version))
            {
                ModMain.Hint("请先选择一个 Minecraft 版本！", ModMain.HintType.Red);
                return;
            }

            // 服务端名称 / 备注在配置向导第一步填写；这里先用一个临时目录名，
            // 下载完成后由配置页保存时按用户输入重命名。
            var name = "新服务器-" + DateTime.Now.ToString("HHmmss");
            var target = Path.Combine(_root, name);
            var suffix = 1;
            while (Directory.Exists(target))
                target = Path.Combine(_root, $"新服务器-{DateTime.Now:HHmmss}-{++suffix}");

            _pendingChoice = new ServerCoreChoice(_selectedCore, version,
                LoaderVersion: _selectedCore is ServerCoreKind.Fabric or ServerCoreKind.Forge or ServerCoreKind.NeoForge
                    ? _selectedBuild
                    : null,
                Build: _selectedCore is ServerCoreKind.Paper or ServerCoreKind.Purpur ? _selectedBuild : null);
            _pendingTarget = PathUtils.AddSlashSuffix(target);
            _pendingPlan = null;
            HintStatus.Visibility = Visibility.Collapsed;
            _installPhaseText = null;

            try
            {
                Directory.CreateDirectory(_pendingTarget);
                if (_selectedCore is ServerCoreKind.Forge or ServerCoreKind.NeoForge)
                    ModMain.Hint("Forge / NeoForge 服务端下载完还要运行安装器，等 1-3 分钟属正常，别关启动器。",
                        ModMain.HintType.Blue);
                // 必须强制重启：LoaderCombo 不会重启已 Finished 的 LoaderDownload，
                // 复用同一页面连续下载第二个服务器时会直接跳过文件下载。
                _installCombo.Start(_pendingTarget, IsForceRestart: true);
                StartProgressBridge();
                OpenSetupWizard(_pendingTarget);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "启动服务端下载失败");
                ModMain.Hint("启动下载失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        /// <summary>
        /// 后台轮询组合加载器进度，转发到配置向导页的状态条上。
        /// 下载开始时页面已经切到配置向导，服务端页里的进度条用户看不到，
        /// 所以这里必须把百分比推到那个正在显示的页面上。
        /// </summary>
        private void StartProgressBridge()
        {
            _progressBridge?.Cancel();
            var cts = new System.Threading.CancellationTokenSource();
            _progressBridge = cts;
            var thread = new System.Threading.Thread(() =>
            {
                while (!cts.Token.WaitHandle.WaitOne(400))
                {
                    var setup = ModMain.FrmServerSetup;
                    if (setup is null) continue;
                    if (_installCombo.State != ModBase.LoadState.Loading) continue;
                    var active = _installCombo.Loaders.FirstOrDefault(l => l.State == ModBase.LoadState.Loading);
                    var text = active?.Name switch
                    {
                        "解析服务端信息" or "准备下载列表" => "正在准备下载列表",
                        "下载服务端文件" => "正在下载服务端文件",
                        "写入服务器配置" => _installPhaseText ?? "正在写入服务器配置",
                        _ => _installPhaseText ?? "正在安装服务端"
                    };
                    setup.OnDownloadProgress(_installCombo.Progress, text);
                }
            })
            { IsBackground = true };
            thread.Start();
        }

        /// <summary>开始下载后立即进入配置向导（下载在后台继续）。</summary>
        private void OpenSetupWizard(string target)
        {
            try
            {
                var setup = new PageServerSetup(target, _pendingChoice);
                ModMain.FrmServerSetup = setup;
                ModMain.FrmDownloadLeft?.PageChange(FormMain.PageSubType.DownloadServerSetup);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "进入服务端配置向导失败");
                ModMain.Hint("下载已开始，但进入配置界面失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        private void OnInstallFinished(ModLoader.LoaderCombo<string> combo)
        {
            // LoaderCombo 在 RaisePreviewFinish 之后才把 State 置为 Finished，
            // 因此这里不能检查 combo.State，否则每次都会被误判为“下载未完成”。
            try
            {
                var target = _pendingTarget!;
                var server = ModServer.Load(target);
                ModServerRegistry.AddRoot(PathUtils.GetLastPart(_root!), _root!);
                if (server is null)
                {
                    ModMain.Hint("服务端文件已下载，但元数据写入失败，请打开目录检查。", ModMain.HintType.Red);
                    return;
                }
                ModServerRegistry.Select(server);
                ModServerRegistry.BrowsingRoot = ModServerRegistry.GetRoots()
                    .FirstOrDefault(r => PathUtils.IsSame(r.Path, _root!));
                ModMain.FrmSelectLeft?.McFolderListUI();
                ModMain.Hint($"服务端 {server.Name} 下载完成，请在配置界面完成设置。", ModMain.HintType.Green);
                // 下载完成即回到配置向导（用户中途退回版本列表时也一并带回来），并自动翻到配置选项
                ModMain.FrmDownloadLeft?.PageChange(FormMain.PageSubType.DownloadServerSetup);
                if (ModMain.FrmServerSetup is { } setup)
                    setup.OnDownloadFinished(server);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "服务端下载完成回调失败");
                ModMain.Hint("下载完成，但进入配置界面失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        #endregion
    }
}