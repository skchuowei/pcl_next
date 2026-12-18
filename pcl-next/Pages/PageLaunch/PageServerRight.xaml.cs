using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MeloongCore;
using Microsoft.Win32;
using PCL.Download.Servers;

namespace PCL
{
    public partial class PageServerRight
    {
        private readonly DispatcherTimer _timer;
        private bool _autoInitStarted;
        private bool _autoInitScheduled;
        private readonly FrameworkElement[] _tabPanels;
        private int _selectedTab;
        private ModServer? _server;
        private FrameworkElement _activeTabPanel;
        private int _tabAnimationToken;
        private readonly Dictionary<string, PluginUpdateInfo> _pluginUpdates = new(StringComparer.OrdinalIgnoreCase);
        private bool _checkingPluginUpdates;
        /// <summary>本次启动已提示过的故障类型，避免同一问题每行输出都弹一次。</summary>
        private readonly HashSet<ServerIssueKind> _reportedIssues = [];

        public PageServerRight()
        {
            InitializeComponent();

            _tabPanels = new FrameworkElement[] { PanStart, PanWorld, PanUptime, PanSettings, PanPlugins, PanLog };

            BtnStart.Click += async (_, _) => await StartServerAsync();
            BtnStop.Click += async (_, _) => await StopServerAsync();
            BtnRestart.Click += async (_, _) =>
            {
                await StopServerAsync();
                await StartServerAsync();
            };
            BtnOpenFolder.Click += (_, _) => OpenFolder(_server?.Path);
            BtnInitialize.Click += async (_, _) => await InitializeAsync();
            BtnSend.Click += (_, _) => SendCommand();
            CmdInput.KeyDown += (_, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Enter) SendCommand();
            };

            BtnWorldOpen.Click += (_, _) => OpenFolder(_server?.WorldPath);
            BtnWorldBackup.Click += async (_, _) => await BackupWorldAsync();

            BtnJavaBrowse.Click += (_, _) => BrowseJava();
            BtnSaveSettings.Click += (_, _) => SaveSettings();
            BtnMoreSettings.Click += (_, _) => OpenMoreSettings();

            BtnOpenPlugins.Click += (_, _) => OpenFolder(_server?.Path + @"plugins\");
            BtnOpenMods.Click += (_, _) => OpenFolder(_server?.Path + @"mods\");
            BtnInstallPlugin.Click += (_, _) => InstallPlugin();
            BtnFindPlugin.Click += (_, _) => FindPluginOnline();
            BtnCheckUpdate.Click += async (_, _) => await CheckPluginUpdatesAsync();

            BtnRefreshLog.Click += (_, _) => RefreshLog();
            BtnClearLog.Click += (_, _) => TextLog.Clear();
            BtnOpenLogFile.Click += (_, _) => OpenLogFile();

            _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _timer.Tick += (_, _) => { UpdateRuntimeLabels(); UpdateStatus(); };
            _timer.Start();

            Loaded += (_, _) => RefreshAll();
            IsVisibleChanged += (_, _) =>
            {
                if (IsVisible) RefreshAll();
            };
            ModServerRuntime.OutputReceived += OnServerOutput;
            ModServerRuntime.StateChanged += () => ModBase.RunInUi(() =>
            {
                UpdateStatus();
                RefreshOverview();
                if (_selectedTab == 5) RefreshLog();
            });
            ModServerRegistry.SelectionChanged += () => ModBase.RunInUi(RefreshAll);
        }

        public void SelectTab(int index)
        {
            ShowTab(index);
            ModMain.FrmServerLeft?.SyncTab(index);
        }

        private void ShowTab(int index)
        {
            if (index < 0 || index >= _tabPanels.Length)
                return;

            var target = _tabPanels[index];
            var previous = _activeTabPanel;
            bool changed = previous is not null && !ReferenceEquals(previous, target);

            _selectedTab = index;
            _activeTabPanel = target;

            if (index == 1) RefreshWorld();
            if (index == 2) UpdateRuntimeLabels();
            if (index == 4) RefreshPlugins();
            if (index == 5) RefreshLog();
            // 首次进入不再自动初始化：由用户在「初始化服务器」卡片手动触发（用户裁决）

            if (changed)
                PanBack.ScrollToHome();

            if (!changed || !IsLoaded || ModAnimation.AniControlEnabled != 0)
            {
                SetTabImmediate(index);
                return;
            }

            AnimateTabSwitch(previous, target);
        }

        /// <summary>
        /// 选项卡内容切换：旧页淡出上移，新页从下方淡入。
        /// 六个页面在 XAML 中叠放在同一个 Grid 单元格里，因此可以做交叉过渡。
        /// </summary>
        private void AnimateTabSwitch(FrameworkElement oldPanel, FrameworkElement newPanel)
        {
            int token = ++_tabAnimationToken;
            foreach (var panel in _tabPanels)
            {
                ModAnimation.AniStop("ServerTab " + panel.Name);
                if (ReferenceEquals(panel, oldPanel) || ReferenceEquals(panel, newPanel))
                    continue;
                panel.Visibility = Visibility.Collapsed;
                panel.Opacity = 1;
                ResetTabTransform(panel);
                panel.IsHitTestVisible = false;
            }

            var oldTransform = EnsureTabTransform(oldPanel);
            var newTransform = EnsureTabTransform(newPanel);
            oldPanel.Visibility = Visibility.Visible;
            oldPanel.IsHitTestVisible = false;
            oldTransform.Y = 0;

            newPanel.Visibility = Visibility.Visible;
            newPanel.Opacity = 0;
            newPanel.IsHitTestVisible = false;
            newTransform.Y = 12;

            var animations = new List<ModAnimation.AniData>
            {
                ModAnimation.AaOpacity(oldPanel, -oldPanel.Opacity, 90, Ease: new ModAnimation.AniEaseOutFluent()),
                ModAnimation.AaTranslateY(oldPanel, -8d - oldTransform.Y, 140, Ease: new ModAnimation.AniEaseInFluent(ModAnimation.AniEasePower.Weak)),
                ModAnimation.AaOpacity(newPanel, 1d, 140, 60, Ease: new ModAnimation.AniEaseOutFluent()),
                ModAnimation.AaTranslateY(newPanel, -newTransform.Y, 180, 60, Ease: new ModAnimation.AniEaseOutFluent(ModAnimation.AniEasePower.ExtraStrong)),
                ModAnimation.AaCode(() =>
                {
                    if (token != _tabAnimationToken) return;
                    oldPanel.Visibility = Visibility.Collapsed;
                    oldPanel.Opacity = 1;
                    ResetTabTransform(oldPanel);
                    newPanel.Opacity = 1;
                    ResetTabTransform(newPanel);
                    newPanel.IsHitTestVisible = true;
                }, After: true)
            };
            ModAnimation.AniStart(animations, "ServerTab " + newPanel.Name);
        }

        private void SetTabImmediate(int index)
        {
            _tabAnimationToken++;
            for (int i = 0; i < _tabPanels.Length; i++)
            {
                var panel = _tabPanels[i];
                ModAnimation.AniStop("ServerTab " + panel.Name);
                bool visible = i == index;
                panel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                panel.Opacity = 1;
                ResetTabTransform(panel);
                panel.IsHitTestVisible = visible;
            }
        }

        private static TranslateTransform EnsureTabTransform(FrameworkElement panel)
        {
            if (panel.RenderTransform is TranslateTransform transform)
                return transform;
            transform = new TranslateTransform();
            panel.RenderTransform = transform;
            return transform;
        }

        private static void ResetTabTransform(FrameworkElement panel)
        {
            if (panel.RenderTransform is TranslateTransform transform)
                transform.Y = 0;
        }

        private void RefreshAll()
        {
            _server = ModServerRegistry.Selected;
            if (_server is null) return;
            var metadata = _server.Metadata;

            TextConsole.Text = ModServerRuntime.LogText;
            TextConsole.ScrollToEnd();
            TextJavaPath.Text = metadata.JavaPath ?? "";
            TextMemMin.Text = metadata.MemoryMinMb.ToString();
            TextMemMax.Text = metadata.MemoryMaxMb.ToString();

            var properties = ServerPropertiesFile.Load(_server.Path + ServerLayout.PropertiesFileName);
            TextPort.Text = properties.GetInt("server-port", metadata.Port).ToString();
            TextMotd.Text = properties.Get("motd") ?? "A Minecraft Server";
            TextMaxPlayers.Text = properties.GetInt("max-players", 20).ToString();
            TextViewDistance.Text = properties.GetInt("view-distance", 10).ToString();
            ChkOnline.Checked = properties.GetBool("online-mode", true);
            ChkPvp.Checked = properties.GetBool("pvp", true);
            var difficulty = properties.Get("difficulty") ?? "easy";
            foreach (MyComboBoxItem item in ComboDifficulty.Items)
                item.IsSelected = string.Equals(item.Tag?.ToString(), difficulty, StringComparison.OrdinalIgnoreCase);

            CardInit.Visibility = !metadata.Initialized || !metadata.EulaAccepted ? Visibility.Visible : Visibility.Collapsed;
            BtnInitialize.Text = !metadata.Initialized
                ? "初始化服务器"
                : metadata.EulaAccepted ? "重新初始化服务器" : "重新初始化（需同意 EULA）";
            LabServerInfo.Text = (metadata.Initialized ? "已初始化" : "未初始化")
                + (metadata.EulaAccepted ? " · 已同意 EULA" : " · 未同意 EULA")
                + $" · 创建于 {metadata.CreatedAt.LocalDateTime:yyyy-MM-dd}";

            RefreshOverview();
            RefreshWorld();
            UpdateRuntimeLabels();
            RefreshPlugins();
            RefreshLog();
            UpdateStatus();

            // 首次进入不再自动初始化：由用户手动点击 BtnInitialize（用户裁决）
        }

        /// <summary>
        /// 首次进入启动选项卡时自动初始化一次；如果用户是从服务器卡片的「设置」直接进来，
        /// 先停在设置页，等他切回启动选项卡再初始化，避免在后台莫名启动服务器。
        /// </summary>
        private void ScheduleAutoInitialize()
        {
            if (_server is null || _server.Metadata.Initialized || ModServerRuntime.IsRunning(_server) ||
                _autoInitStarted || _autoInitScheduled)
                return;
            _autoInitScheduled = true;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                _autoInitScheduled = false;
                if (_autoInitStarted || _server is null || _selectedTab != 0 || _server.Metadata.Initialized) return;
                _autoInitStarted = true;
                _ = InitializeAsync();
            }));
        }

        private void UpdateStatus()
        {
            var server = _server;
            if (server is null) return;
            var running = ModServerRuntime.IsRunning(server);
            LabRunStatus.Text = running ? "运行中" : "已停止";
            LabRunTime.Text = running && ModServerRuntime.StartedAt is { } started
                ? FormatDuration(DateTimeOffset.Now - started)
                : "00:00:00";
            BtnStart.IsEnabled = !running && server.Metadata.Initialized && server.Metadata.EulaAccepted;
            BtnStop.IsEnabled = running;
            BtnRestart.IsEnabled = server.Metadata.Initialized && server.Metadata.EulaAccepted;
            BtnInitialize.IsEnabled = !running;
            if (ModMain.FrmServerLeft is not null) ModMain.FrmServerLeft.Refresh();
        }

        private void UpdateRuntimeLabels()
        {
            var server = _server;
            if (server is null) return;
            var metadata = server.Metadata;
            var running = ModServerRuntime.IsRunning(server);
            var session = running && ModServerRuntime.StartedAt is { } started ? DateTimeOffset.Now - started : TimeSpan.Zero;
            LabSessionTime.Text = FormatDuration(session);
            LabTotalTime.Text = FormatDuration(TimeSpan.FromSeconds(metadata.TotalRuntimeSeconds + (long)session.TotalSeconds));
            LabLaunchCount.Text = metadata.LaunchCount.ToString();
            LabLastStart.Text = metadata.LastStartedAt?.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss") ?? "从未启动";
            LabLastStop.Text = metadata.LastStoppedAt?.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss") ?? "—";
            if (running) LabRunTime.Text = FormatDuration(session);
        }

        /// <summary>
        /// 「启动」页顶部的服务器概览：核心、端口、Java、内存、世界、插件/Mod 数量、
        /// 最近启动与累计运行、服务器目录。信息全部来自 .pcl-server.json 与目录扫描。
        /// </summary>
        private void RefreshOverview()
        {
            var server = _server;
            if (server is null) return;
            var metadata = server.Metadata;

            LabOvCore.Text = server.CoreDisplay;
            LabOvPort.Text = server.Port.ToString();
            if (metadata.JavaMajor > 0)
                LabOvJava.Text = $"Java {metadata.JavaMajor}" + (string.IsNullOrEmpty(metadata.JavaPath) ? "（系统默认）" : "");
            else
                LabOvJava.Text = string.IsNullOrEmpty(metadata.JavaPath) ? "尚未指定（跟随系统）" : "已指定（版本未知）";
            LabOvJava.ToolTip = string.IsNullOrEmpty(metadata.JavaPath) ? null : metadata.JavaPath;

            LabOvMemory.Text = $"{metadata.MemoryMinMb} - {metadata.MemoryMaxMb} MB";
            LabOvWorld.Text = server.WorldName;

            var plugins = CountJars(Path.Combine(server.Path, "plugins"));
            var mods = CountJars(Path.Combine(server.Path, "mods"));
            LabOvPlugins.Text = $"plugins {plugins} · mods {mods}";

            var lastStart = metadata.LastStartedAt?.LocalDateTime.ToString("yyyy-MM-dd HH:mm:ss") ?? "从未启动";
            if (metadata.LaunchCount > 0)
                lastStart += $" · 累计 {FormatDuration(TimeSpan.FromSeconds(metadata.TotalRuntimeSeconds))} · 共 {metadata.LaunchCount} 次";
            LabOvLastStart.Text = lastStart;

            LabOvDir.Text = server.Path;
            LabOvDir.ToolTip = server.Path;
        }

        private void RefreshWorld()
        {
            var server = _server;
            if (server is null) return;
            LabWorldName.Text = server.WorldName;
            LabWorldPath.Text = server.WorldPath;
            try
            {
                var info = new DirectoryInfo(server.WorldPath);
                if (!info.Exists)
                {
                    LabWorldSize.Text = "尚未生成";
                    LabWorldTime.Text = "—";
                    return;
                }
                LabWorldSize.Text = FormatBytes(DirectorySize(info));
                LabWorldTime.Text = info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss");
            }
            catch (Exception ex)
            {
                LabWorldSize.Text = "读取失败";
                LabWorldTime.Text = ex.Message;
            }
        }

        private void RefreshPlugins()
        {
            var server = _server;
            if (server is null) return;
            var kind = server.Metadata.CoreKind;
            if (kind == ServerCoreKind.Vanilla)
            {
                LabPluginInfo.Text = "原版服务端不支持插件或 Mod。";
                PanPluginList.Children.Clear();
                PanPluginList.Children.Add(new TextBlock
                {
                    Text = "如果需要插件，请重新下载 Paper / Purpur 服务端；如果需要 Mod，请使用 Fabric 服务端。",
                    Opacity = 0.5,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 4)
                });
                BtnInstallPlugin.IsEnabled = false;
                BtnFindPlugin.IsEnabled = false;
                BtnCheckUpdate.IsEnabled = false;
                BtnOpenPlugins.IsEnabled = false;
                BtnOpenMods.IsEnabled = false;
                return;
            }

            BtnInstallPlugin.IsEnabled = true;
            BtnFindPlugin.IsEnabled = true;
            BtnCheckUpdate.IsEnabled = !_checkingPluginUpdates;
            var useMods = kind is ServerCoreKind.Fabric or ServerCoreKind.Forge or ServerCoreKind.NeoForge;
            var pluginFolder = Path.Combine(server.Path, "plugins");
            var modFolder = Path.Combine(server.Path, "mods");
            var plugins = CountJars(pluginFolder);
            var mods = CountJars(modFolder);
            LabPluginInfo.Text = $"plugins：{plugins} 个 jar；mods：{mods} 个 jar。";
            BtnInstallPlugin.Text = useMods ? "安装 Mod" : "安装插件";
            BtnOpenPlugins.IsEnabled = !useMods;
            BtnOpenMods.IsEnabled = useMods;

            PanPluginList.Children.Clear();
            var folder = useMods ? modFolder : pluginFolder;
            try { Directory.CreateDirectory(folder); } catch { }
            var jars = Directory.Exists(folder)
                ? Directory.EnumerateFiles(folder, "*.jar*", SearchOption.TopDirectoryOnly)
                    .Where(path => path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                                   path.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList()
                : [];
            if (jars.Count == 0)
            {
                PanPluginList.Children.Add(new TextBlock
                {
                    Text = "暂无已安装的插件或 Mod。",
                    Opacity = 0.5,
                    FontSize = 12,
                    Margin = new Thickness(0, 4, 0, 4)
                });
                return;
            }

            // 先整轮读一遍元信息：依赖判断需要知道「已启用的插件都叫什么」，不能边读边判。
            var entries = jars.Select(path => (Path: path,
                Disabled: path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase),
                Info: PluginJarReader.Read(path))).ToList();
            var installedNames = entries
                .Where(entry => !entry.Disabled && !string.IsNullOrWhiteSpace(entry.Info?.Name))
                .Select(entry => entry.Info.Name)
                .ToList();

            foreach (var entry in entries)
            {
                var path = entry.Path;
                var disabled = entry.Disabled;
                var fileName = Path.GetFileName(path);
                var displayName = disabled ? fileName[..^".disabled".Length] : fileName;
                var info = entry.Info;
                var title = string.IsNullOrWhiteSpace(info?.Name) ? displayName : info.Name;
                var details = new List<string>();
                _pluginUpdates.TryGetValue(path, out var update);
                if (update is not null)
                    details.Add($"可更新 → v{DisplayVersion(update.LatestVersion)}");
                if (info is not null && !disabled)
                {
                    var missing = info.Depends
                        .Where(dependency => !ModServerPlugins.IsSatisfied(dependency, installedNames))
                        .ToList();
                    if (missing.Count > 0)
                        details.Add("缺少依赖：" + string.Join("、", missing));
                    var missingSoft = info.SoftDepends
                        .Where(dependency => !ModServerPlugins.IsSatisfied(dependency, installedNames))
                        .ToList();
                    if (missingSoft.Count > 0)
                        details.Add("缺少可选依赖：" + string.Join("、", missingSoft));
                }
                details.Add(disabled ? "已停用" : "已启用");
                if (!string.IsNullOrWhiteSpace(info?.Version))
                    details.Add("v" + DisplayVersion(info.Version));
                if (!string.IsNullOrWhiteSpace(info?.Platform))
                    details.Add(info.Platform);
                details.Add(displayName);
                details.Add(FormatBytes(new FileInfo(path).Length));
                if (info is null)
                    details.Add("未识别元信息");
                var item = new MyListItem
                {
                    Title = title,
                    Info = string.Join(" · ", details),
                    Height = 42d,
                    Type = MyListItem.CheckType.Clickable
                };
                var buttons = new List<MyIconButton>();
                if (update is not null)
                {
                    var updateButton = new MyIconButton
                    {
                        Logo = ModBase.Logo.IconButtonRefresh,
                        ToolTip = $"更新到 v{DisplayVersion(update.LatestVersion)}"
                    };
                    updateButton.Click += async (_, _) => await UpdatePluginAsync(path, update);
                    buttons.Add(updateButton);
                }
                var toggle = new MyIconButton
                {
                    Logo = ModBase.Logo.IconButtonInfo,
                    ToolTip = disabled ? "启用" : "停用"
                };
                toggle.Click += (_, _) => TogglePlugin(path);
                var delete = new MyIconButton
                {
                    Logo = ModBase.Logo.IconButtonDelete,
                    ToolTip = "删除"
                };
                delete.Click += (_, _) => DeletePlugin(path);
                buttons.Add(toggle);
                buttons.Add(delete);
                item.Buttons = buttons;
                PanPluginList.Children.Add(item);
            }
        }

        private string GetPluginFolder(ModServer server) =>
            Path.Combine(server.Path,
                server.Metadata.CoreKind is ServerCoreKind.Fabric or ServerCoreKind.Forge or ServerCoreKind.NeoForge
                    ? "mods"
                    : "plugins");

        /// <summary>
        /// 打开资源下载页并把保存目标绑定到当前服务器：后端服务器去插件页，Mod 服务器去 Mod 页。
        /// </summary>
        private void FindPluginOnline()
        {
            var server = _server;
            if (server is null)
                return;
            if (server.Metadata.CoreKind == ServerCoreKind.Vanilla)
            {
                ModMain.Hint("原版服务端不支持插件或 Mod。", ModMain.HintType.Red);
                return;
            }
            var useMods = server.Metadata.CoreKind is ServerCoreKind.Fabric or ServerCoreKind.Forge or ServerCoreKind.NeoForge;
            var folder = GetPluginFolder(server);
            try { Directory.CreateDirectory(folder); } catch { }
            // 详情页保存时先查 CachedFolder，把这个服务器的目录放进去就能直接装到它的目录里；
            // ServerSaveFolder 让插件页的「安装到」下拉预先选中这台服务器（选中后保存不再弹对话框）
            PageDownloadResourceDetail.CachedFolder[useMods ? PCLCS.ResourceTypes.Mod : PCLCS.ResourceTypes.Plugin] = folder;
            PageDownloadResourceDetail.ServerSaveFolder[PCLCS.ResourceTypes.Plugin] = folder;
            ModMain.FrmMain?.PageChange(
                new FormMain.PageStackData { Page = FormMain.PageType.Download },
                useMods ? FormMain.PageSubType.DownloadMod : FormMain.PageSubType.DownloadPlugin);
            ModMain.Hint(useMods
                ? $"在 Mod 页点「保存」会默认装到「{server.Name}」的 mods 文件夹，重启服务器后生效。"
                : $"在插件页点「保存」会默认装到「{server.Name}」的 plugins 文件夹，重启服务器后生效。",
                ModMain.HintType.Blue);
        }

        private void InstallPlugin()
        {
            var server = _server;
            if (server is null) return;
            var folder = GetPluginFolder(server);
            var dialog = new OpenFileDialog
            {
                Title = server.Metadata.CoreKind is ServerCoreKind.Fabric or ServerCoreKind.Forge or ServerCoreKind.NeoForge
                    ? "选择要安装的 Mod"
                    : "选择要安装的插件",
                Filter = "Minecraft 插件 / Mod (*.jar)|*.jar",
                CheckFileExists = true,
                Multiselect = true
            };
            if (dialog.ShowDialog() != true) return;

            try
            {
                Directory.CreateDirectory(folder);
                var copied = 0;
                foreach (var source in dialog.FileNames)
                {
                    var target = Path.Combine(folder, Path.GetFileName(source));
                    if (File.Exists(target))
                    {
                        if (ModMain.MyMsgBox($"插件 {Path.GetFileName(source)} 已存在，是否覆盖？", "覆盖插件", "覆盖", "跳过", IsWarn: true) != 1)
                            continue;
                    }
                    File.Copy(source, target, true);
                    copied++;
                }
                RefreshPlugins();
                if (copied > 0)
                    ModMain.Hint($"已安装 {copied} 个插件 / Mod，重启服务器后生效。", ModMain.HintType.Green);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "安装插件失败");
                ModMain.Hint("安装插件失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        private void TogglePlugin(string path)
        {
            try
            {
                var disabled = path.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
                var target = disabled ? path[..^".disabled".Length] : path + ".disabled";
                if (File.Exists(target))
                {
                    ModMain.Hint("同名文件已存在，无法切换启用状态。", ModMain.HintType.Red);
                    return;
                }
                File.Move(path, target);
                RefreshPlugins();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "切换插件启用状态失败");
                ModMain.Hint("切换插件状态失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        private void DeletePlugin(string path)
        {
            var name = Path.GetFileName(path);
            var folder = Path.GetDirectoryName(path);
            if (folder is null)
                return;
            if (ModMain.MyMsgBox(
                    $"确定要删除 {name} 吗？删除前会自动备份到 {ModServerPlugins.BackupFolderName}，备份文件不会自动加载。",
                    "删除插件", "删除", "取消", IsWarn: true) != 1)
                return;
            try
            {
                var backup = ModServerPlugins.Backup(folder, path);
                File.Delete(path);
                _pluginUpdates.Remove(path);
                RefreshPlugins();
                ModMain.Hint($"已删除 {name}，备份在 {Path.GetRelativePath(folder, backup)}。", ModMain.HintType.Green);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "删除插件失败");
                ModMain.Hint("删除插件失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        /// <summary>
        /// 用文件 SHA1 到 Modrinth 查新版本。CurseForge 需要 API Key，本轮不查。
        /// 只查不装：结果显示在列表项里，由用户点「更新」逐个确认。
        /// </summary>
        private async Task CheckPluginUpdatesAsync()
        {
            var server = _server;
            if (server is null || _checkingPluginUpdates)
                return;
            var folder = GetPluginFolder(server);
            if (!Directory.Exists(folder))
            {
                ModMain.Hint("这个服务器还没有插件目录。", ModMain.HintType.Blue);
                return;
            }
            var jars = Directory.EnumerateFiles(folder, "*.jar*", SearchOption.TopDirectoryOnly)
                .Where(path => path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                               path.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (jars.Count == 0)
            {
                ModMain.Hint("目录里还没有插件，先装一个再检查更新。", ModMain.HintType.Blue);
                return;
            }

            _checkingPluginUpdates = true;
            BtnCheckUpdate.IsEnabled = false;
            BtnCheckUpdate.Text = "正在检查…";
            _pluginUpdates.Clear();
            var found = 0;
            var failed = 0;
            try
            {
                foreach (var path in jars)
                {
                    try
                    {
                        var update = await ModServerPlugins.CheckModrinthUpdateAsync(path);
                        if (update is not null)
                        {
                            _pluginUpdates[path] = update;
                            found++;
                        }
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        Logger.Warn(ex, "检查插件更新失败：" + path);
                    }
                }
            }
            finally
            {
                _checkingPluginUpdates = false;
                BtnCheckUpdate.IsEnabled = true;
                BtnCheckUpdate.Text = "检查更新";
                if (_selectedTab == 4)
                    RefreshPlugins();
            }

            if (found > 0)
                ModMain.Hint($"检查完成：{found} 个插件有新版本，点列表里的刷新图标即可更新。", ModMain.HintType.Green);
            else if (failed > 0)
                ModMain.Hint($"检查完成：没有发现更新（{failed} 个查询失败，可能是网络问题）。", ModMain.HintType.Red);
            else
                ModMain.Hint($"检查完成：{jars.Count} 个插件都是最新版本，或不在 Modrinth 上。", ModMain.HintType.Blue);
        }

        private async Task UpdatePluginAsync(string path, PluginUpdateInfo update)
        {
            var folder = Path.GetDirectoryName(path);
            if (folder is null)
                return;
            var name = Path.GetFileName(path);
            if (ModMain.MyMsgBox(
                    $"把 {name} 更新到 v{DisplayVersion(update.LatestVersion)}？旧文件会先备份到 {ModServerPlugins.BackupFolderName}，需要重启服务器生效。",
                    "更新插件", "更新", "取消") != 1)
                return;
            try
            {
                ModMain.Hint("正在下载新版本…", ModMain.HintType.Blue);
                var newPath = await ModServerPlugins.ApplyUpdateAsync(folder, path, update);
                _pluginUpdates.Remove(path);
                RefreshPlugins();
                ModMain.Hint($"已更新到 v{DisplayVersion(update.LatestVersion)}（{Path.GetFileName(newPath)}），重启服务器后生效。",
                    ModMain.HintType.Green);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "更新插件失败");
                ModMain.Hint("更新失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        /// <summary>
        /// 显示用版本号：Modrinth 的 version_number 常自带前缀 v（如 v5.5.95-bukkit），
        /// 外面再拼一个 v 就会变成「vv5.5.95」，这里统一去掉前缀，由调用方决定要不要加 v。
        /// </summary>
        private static string DisplayVersion(string version) =>
            string.IsNullOrEmpty(version)
                ? version
                : version[0] is 'v' or 'V' ? version[1..] : version;

        private void RefreshLog()
        {
            var text = ModServerRuntime.GetLogTail(1500);
            if (string.IsNullOrWhiteSpace(text) && _server is not null)
            {
                var logFile = Path.Combine(_server.Path, "logs", "latest.log");
                if (File.Exists(logFile))
                {
                    try
                    {
                        using var stream = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        using var reader = new StreamReader(stream);
                        var lines = new System.Collections.Generic.List<string>();
                        string line;
                        while ((line = reader.ReadLine()) is not null)
                        {
                            lines.Add(line);
                            if (lines.Count > 400) lines.RemoveAt(0);
                        }
                        text = string.Join(Environment.NewLine, lines);
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "读取服务器日志文件失败");
                    }
                }
            }
            TextLog.Text = text;
            TextLog.ScrollToEnd();
        }

        private async Task InitializeAsync()
        {
            var server = _server;
            if (server is null || ModServerRuntime.IsRunning(server)) return;
            HintStart.Visibility = Visibility.Collapsed;
            CardInit.Visibility = Visibility.Visible;
            BtnInitialize.IsEnabled = false;
            try
            {
                if (ServerLayout.IsEulaAccepted(server.Path))
                {
                    MarkInitialized(server);
                    ShowStartHint("检测到 eula.txt 已同意，服务器可以直接启动。", MyHint.Themes.Blue);
                    return;
                }
                AppendConsole("[PCL] 正在初始化服务器：第一次启动会在生成 eula.txt / server.properties 后退出。");
                var result = await ModServerRuntime.StartAsync(server, initializeOnly: true);
                if (result.TimedOut)
                {
                    ShowStartHint($"初始化超时：服务器在 {ModServerRuntime.InitializationTimeoutSeconds} 秒内没有退出。请检查 Java 是否可用、端口是否被占用，或查看控制台输出。", MyHint.Themes.Red);
                    return;
                }

                var eulaAccepted = ServerLayout.IsEulaAccepted(server.Path);
                if (eulaAccepted)
                {
                    MarkInitialized(server);
                    ShowStartHint("服务器已初始化完成，可以直接启动。", MyHint.Themes.Blue);
                    return;
                }

                var accepted = AskEula();
                if (!accepted)
                {
                    // 文件已经生成，只是没有同意协议：标记为已初始化，下次不再自动跑一遍，
                    // 由用户点「重新初始化」显式重试。
                    server.Metadata.Initialized = true;
                    server.Metadata.EulaAccepted = false;
                    server.Save();
                    ShowStartHint("尚未同意 Minecraft EULA，服务器不会启动。你可以稍后点击「重新初始化服务器」重新尝试。", MyHint.Themes.Yellow);
                    return;
                }

                ServerLayout.WriteEula(server.Path, true);
                MarkInitialized(server);
                ShowStartHint("已同意 Minecraft EULA，正在启动服务器……", MyHint.Themes.Blue);
                await StartServerAsync();
                return;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "初始化服务器失败");
                ShowStartHint("初始化失败：" + ex.Message, MyHint.Themes.Red);
            }
            finally
            {
                BtnInitialize.IsEnabled = true;
                UpdateStatus();
                RefreshAll();
            }
        }

        private void MarkInitialized(ModServer server)
        {
            server.Metadata.Initialized = true;
            server.Metadata.EulaAccepted = ServerLayout.IsEulaAccepted(server.Path);
            server.Metadata.EulaAcceptedAt = DateTimeOffset.Now;
            server.Save();
            CardInit.Visibility = Visibility.Collapsed;
        }

        private bool AskEula()
        {
            while (true)
            {
                var result = ModMain.MyMsgBox(
                    "服务器已经生成 eula.txt，但因为尚未同意 Minecraft 最终用户许可协议（EULA）而退出。\n\n" +
                    "只有同意该协议后服务器才能继续启动。是否同意？\n" +
                    "协议原文：https://aka.ms/MinecraftEULA",
                    "Minecraft EULA",
                    "同意并继续", "暂不同意", "查看 EULA", IsWarn: true);
                switch (result)
                {
                    case 1:
                        return true;
                    case 3:
                        try
                        {
                            ModBase.StartProcess(new ProcessStartInfo { FileName = "https://aka.ms/MinecraftEULA", UseShellExecute = true });
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn(ex, "打开 Minecraft EULA 页面失败");
                        }
                        continue;
                    default:
                        return false;
                }
            }
        }

        private async Task StartServerAsync()
        {
            var server = _server;
            if (server is null) return;
            if (!server.Metadata.Initialized || !server.Metadata.EulaAccepted)
            {
                await InitializeAsync();
                return;
            }
            if (ModServerRuntime.IsRunning(server)) return;
            if (!ModServerRuntime.IsPortAvailable(server.Port))
            {
                ShowStartHint($"端口 {server.Port} 已被占用，请先在「服务器设置」里换一个端口。", MyHint.Themes.Red);
                return;
            }

            HintStart.Visibility = Visibility.Collapsed;
            HintDiagnosis.Visibility = Visibility.Collapsed;
            _reportedIssues.Clear();
            BtnStart.IsEnabled = false;
            try
            {
                await ModServerRuntime.StartAsync(server, initializeOnly: false);
                ShowStartHint("服务器已启动。", MyHint.Themes.Blue);
                UpdateStatus();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "启动服务器失败");
                ShowStartHint("启动失败：" + ex.Message, MyHint.Themes.Red);
            }
            finally
            {
                UpdateStatus();
            }
        }

        private async Task StopServerAsync()
        {
            try
            {
                await ModServerRuntime.StopAsync();
                AppendConsole("[PCL] 已发送停止指令。");
            }
            catch (Exception ex)
            {
                ShowStartHint("停止服务器失败：" + ex.Message, MyHint.Themes.Red);
            }
            finally
            {
                UpdateStatus();
            }
        }

        private void SendCommand()
        {
            var command = CmdInput.Text.Trim();
            if (string.IsNullOrEmpty(command)) return;
            try
            {
                ModServerRuntime.SendCommand(command);
                CmdInput.Text = "";
            }
            catch (Exception ex)
            {
                ShowStartHint("发送命令失败：" + ex.Message, MyHint.Themes.Red);
            }
        }

        private void AppendConsole(string line)
        {
            ModBase.RunInUi(() =>
            {
                TextConsole.AppendText(line + Environment.NewLine);
                if (TextConsole.Text.Length > 200_000)
                    TextConsole.Text = TextConsole.Text[^120_000..];
                TextConsole.ScrollToEnd();
            });
        }

        private void OnServerOutput(string line)
        {
            AppendConsole(line);
            ReportDiagnosis(line);
        }

        /// <summary>
        /// 逐行做故障诊断：命中常见启动失败特征时在「启动」页给出说明与建议，
        /// 同一次启动里同类型故障只提示一次。
        /// </summary>
        private void ReportDiagnosis(string line)
        {
            var issue = ServerLogDiagnostics.DetectLine(line);
            if (issue is null || !_reportedIssues.Add(issue.Kind)) return;

            ShowDiagnosis(issue);
            Logger.Warn($"[Server] 检测到故障（{issue.Kind}）：{issue.Title}");
        }

        private void ShowDiagnosis(ServerIssue issue)
        {
            var theme = issue.Kind is ServerIssueKind.EulaNotAccepted
                ? MyHint.Themes.Yellow
                : MyHint.Themes.Red;
            ModBase.RunInUi(() =>
            {
                HintDiagnosis.Text = $"{issue.Title}：{issue.Suggestion}";
                HintDiagnosis.Theme = theme;
                HintDiagnosis.Visibility = Visibility.Visible;
            });
        }

        private void ShowStartHint(string message, MyHint.Themes theme)
        {
            HintStart.Text = message;
            HintStart.Theme = theme;
            HintStart.Visibility = Visibility.Visible;
        }

        private void OpenFolder(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                if (path.EndsWith('\\') || path.EndsWith('/')) Directory.CreateDirectory(path);
                if (!Directory.Exists(path)) Directory.CreateDirectory(path);
                ModBase.StartProcess(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                ModMain.Hint("打开文件夹失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        private async Task BackupWorldAsync()
        {
            var server = _server;
            if (server is null) return;
            if (!Directory.Exists(server.WorldPath))
            {
                ModMain.Hint("世界尚未生成，无法备份。", ModMain.HintType.Red);
                return;
            }
            if (ModServerRuntime.IsRunning(server) &&
                ModMain.MyMsgBox("服务器正在运行，备份可能不完整。仍要继续吗？", "备份世界", "继续", "取消", IsWarn: true) != 1)
                return;

            var backups = Path.Combine(server.Path, "backups");
            Directory.CreateDirectory(backups);
            var target = Path.Combine(backups, $"world-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
            ModMain.Hint("正在备份世界……", Log: false);
            try
            {
                await Task.Run(() => ZipFile.CreateFromDirectory(server.WorldPath, target, CompressionLevel.Fastest, false));
                ModMain.Hint("世界已备份到 " + target, ModMain.HintType.Green);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "备份世界失败");
                ModMain.Hint("备份失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        private void BrowseJava()
        {
            var dialog = new OpenFileDialog
            {
                Title = "选择 java.exe",
                Filter = "Java 可执行文件 (java.exe)|java.exe|可执行文件 (*.exe)|*.exe",
                CheckFileExists = true
            };
            if (dialog.ShowDialog() == true) TextJavaPath.Text = dialog.FileName;
        }

        private void SaveSettings()
        {
            var server = _server;
            if (server is null) return;
            if (!int.TryParse(TextMemMin.Text.Trim(), out var memMin) || memMin < 512 || memMin > 65536 ||
                !int.TryParse(TextMemMax.Text.Trim(), out var memMax) || memMax < memMin || memMax > 65536)
            {
                ModMain.Hint("内存范围无效：最小 512 MB，最大不超过 65536 MB，且最大不能小于最小。", ModMain.HintType.Red);
                return;
            }
            if (!int.TryParse(TextPort.Text.Trim(), out var port) || port < 1 || port > 65535)
            {
                ModMain.Hint("端口必须是 1-65535 之间的整数。", ModMain.HintType.Red);
                return;
            }
            if (!int.TryParse(TextMaxPlayers.Text.Trim(), out var maxPlayers) || maxPlayers < 1 || maxPlayers > 1000)
            {
                ModMain.Hint("最大人数必须是 1-1000 之间的整数。", ModMain.HintType.Red);
                return;
            }
            if (!int.TryParse(TextViewDistance.Text.Trim(), out var viewDistance) || viewDistance < 3 || viewDistance > 32)
            {
                ModMain.Hint("视距必须是 3-32 之间的整数。", ModMain.HintType.Red);
                return;
            }

            var properties = ServerPropertiesFile.Load(server.Path + ServerLayout.PropertiesFileName);
            properties.Set("server-port", port);
            properties.Set("motd", TextMotd.Text.Trim());
            properties.Set("max-players", maxPlayers);
            properties.Set("view-distance", viewDistance);
            properties.Set("online-mode", ChkOnline.Checked);
            properties.Set("pvp", ChkPvp.Checked);
            properties.Set("difficulty", (ComboDifficulty.SelectedItem as MyComboBoxItem)?.Tag?.ToString() ?? "easy");
            properties.Save();

            server.Metadata.MemoryMinMb = memMin;
            server.Metadata.MemoryMaxMb = memMax;
            server.Metadata.Port = port;
            server.Metadata.JavaPath = string.IsNullOrWhiteSpace(TextJavaPath.Text) ? null : TextJavaPath.Text.Trim();
            server.Save();
            ServerLayout.WriteStartScripts(server.Path, server.Metadata.Jar, new ServerLaunchSettings
            {
                MemoryMinMb = memMin,
                MemoryMaxMb = memMax,
                JavaPath = server.Metadata.JavaPath
            });

            HintSettings.Text = "设置已保存，重启服务器后生效。";
            HintSettings.Theme = MyHint.Themes.Blue;
            HintSettings.Visibility = Visibility.Visible;
            RefreshAll();
        }

        private void OpenMoreSettings()
        {
            var server = _server;
            if (server is null) return;
            var file = server.Path + ServerLayout.PropertiesFileName;
            if (!File.Exists(file)) ServerLayout.EnsureServerProperties(server.Path, new ServerLaunchSettings());
            ModBase.OpenFile(file);
        }

        private void OpenLogFile()
        {
            var server = _server;
            if (server is null) return;
            try
            {
                var latest = Path.Combine(server.Path, "logs", "latest.log");
                if (File.Exists(latest))
                {
                    ModBase.OpenFile(latest);
                    return;
                }
                var folder = Path.Combine(server.Path, "PCL");
                Directory.CreateDirectory(folder);
                var file = Path.Combine(folder, "ServerConsole.log");
                File.WriteAllText(file, ModServerRuntime.LogText);
                ModBase.OpenFile(file);
            }
            catch (Exception ex)
            {
                ModMain.Hint("打开日志失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        private static int CountJars(string folder)
        {
            try
            {
                return Directory.Exists(folder)
                    ? Directory.EnumerateFiles(folder, "*.jar*").Count(path =>
                        path.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) ||
                        path.EndsWith(".jar.disabled", StringComparison.OrdinalIgnoreCase))
                    : 0;
            }
            catch
            {
                return 0;
            }
        }

        private static long DirectorySize(DirectoryInfo directory)
        {
            long size = 0;
            foreach (var file in directory.EnumerateFiles("*", SearchOption.AllDirectories))
            {
                try { size += file.Length; } catch { }
            }
            return size;
        }

        private static string FormatBytes(long bytes)
        {
            string[] units = ["B", "KB", "MB", "GB"];
            double value = bytes;
            var unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return $"{value:0.##} {units[unit]}";
        }

        private static string FormatDuration(TimeSpan span)
        {
            if (span.TotalDays >= 1) return $"{(int)span.TotalDays} 天 {span.Hours} 小时 {span.Minutes} 分";
            if (span.TotalHours >= 1) return $"{(int)span.TotalHours} 小时 {span.Minutes} 分 {span.Seconds} 秒";
            if (span.TotalMinutes >= 1) return $"{(int)span.TotalMinutes} 分 {span.Seconds} 秒";
            return $"{(int)Math.Max(0, span.TotalSeconds)} 秒";
        }
    }
}

