using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using MeloongCore;
using MeloongCore.Extensions;
using MeloongCore.Wpf;
using PCL.Download;
using PCL.Download.Servers;

namespace PCL
{
    public partial class PageDownloadServer
    {
        private readonly ServerCoreCatalog _catalog;
        private readonly ModLoader.LoaderCombo<string> _installCombo;
        private readonly ModNet.LoaderDownload _downloadLoader;
        private string? _root;
        private ServerCoreChoice? _pendingChoice;
        private ServerCorePlan? _pendingPlan;
        private string? _pendingTarget;
        private bool _loadingVersions;
        private bool _versionsLoaded;
        private int _buildLoadToken;

        public PageDownloadServer()
        {
            InitializeComponent();

            var sourceMode = (McVersionSourceMode)Math.Clamp(Settings.Get<int>("ToolDownloadVersion"), 0, 2);
            _catalog = new ServerCoreCatalog(manifestMode: sourceMode);

            ComboCore.Items.Add(new MyComboBoxItem { Content = "原版（Vanilla）", Tag = ServerCoreKind.Vanilla });
            ComboCore.Items.Add(new MyComboBoxItem { Content = "Paper", Tag = ServerCoreKind.Paper });
            ComboCore.Items.Add(new MyComboBoxItem { Content = "Purpur", Tag = ServerCoreKind.Purpur });
            ComboCore.Items.Add(new MyComboBoxItem { Content = "Fabric", Tag = ServerCoreKind.Fabric });
            ComboCore.SelectedIndex = 0;
            TextName.Text = "新服务器";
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

                var settings = new ServerLaunchSettings
                {
                    MemoryMinMb = 1024,
                    MemoryMaxMb = 4096,
                    Port = 25565,
                    Motd = $"{plan.DisplayName} Server"
                };
                ServerLayout.EnsureServerProperties(target, settings);
                ServerLayout.WriteEula(target, false);
                ServerLayout.WriteStartScripts(target, plan.JarName, settings);

                var metadata = new ModServerMetadata
                {
                    Name = PathUtils.GetLastPart(target),
                    CoreKind = plan.Choice.Kind,
                    MinecraftVersion = plan.Choice.MinecraftVersion,
                    LoaderVersion = plan.Choice.LoaderVersion,
                    Build = plan.Choice.Build,
                    Jar = plan.JarName,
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
            { ProgressWeight = 0.5d };

            _installCombo = new ModLoader.LoaderCombo<string>("安装服务端", [resolveTask, prepareTask, _downloadLoader, finishTask]);
            PageLoaderInit(Load, PanLoad, PanContent, null, _installCombo, OnInstallFinished, AutoRun: false);
            CoreKindChanged();

            BtnRoot.Click += (_, _) => SelectRoot();
            BtnInstall.Click += (_, _) => StartInstall();
            BtnRefresh.Click += (_, _) => ReloadVersions(true);
            BtnOpenRoot.Click += (_, _) => OpenRoot();
            ComboCore.SelectionChanged += (_, _) => OnCoreChanged();
            ComboMcVersion.SelectionChanged += (_, _) => LoadBuilds();
            Loaded += (_, _) =>
            {
                if (_versionsLoaded) return;
                _versionsLoaded = true;
                ReloadVersions(false);
            };
        }

        /// <summary>侧栏刷新按钮与从服务器页返回时调用。</summary>
        public void ReloadFromOutside()
        {
            _versionsLoaded = false;
            ReloadVersions(true);
        }

        private void SelectRoot()
        {
            var folder = Dialogs.SelectFolder("选择服务器安装根目录", false).FirstOrDefault();
            if (folder is null) return;
            _root = PathUtils.AddSlashSuffix(folder);
            LabRoot.Text = _root;
            BtnOpenRoot.IsEnabled = true;
        }

        private void OpenRoot()
        {
            if (string.IsNullOrEmpty(_root) || !Directory.Exists(_root)) return;
            ModBase.StartProcess(new ProcessStartInfo { FileName = _root, UseShellExecute = true });
        }

        private ServerCoreKind SelectedCore
            => (ServerCoreKind)((MyComboBoxItem)ComboCore.SelectedItem).Tag;

        private string? SelectedVersion
            => (ComboMcVersion.SelectedItem as MyComboBoxItem)?.Tag as string;

        private void OnCoreChanged()
        {
            if (!IsLoaded) return;
            CoreKindChanged();
        }

        private void CoreKindChanged()
        {
            var kind = SelectedCore;
            var showBuild = kind is ServerCoreKind.Paper or ServerCoreKind.Purpur or ServerCoreKind.Fabric;
            CardBuild.Visibility = showBuild ? Visibility.Visible : Visibility.Collapsed;
            LabBuild.Text = kind == ServerCoreKind.Fabric ? "加载器" : "构建";
            LabBuildHint.Text = kind switch
            {
                ServerCoreKind.Paper => "默认选择最新的稳定构建；插件服建议使用 Paper。",
                ServerCoreKind.Purpur => "Purpur 基于 Paper，提供更多可配置项。",
                ServerCoreKind.Fabric => "Fabric 服务端需要先安装 Fabric Loader；没有 Mod 时也可以直接启动。",
                _ => ""
            };
            LoadBuilds();
        }

        private void ReloadVersions(bool force)
        {
            if (_loadingVersions) return;
            _loadingVersions = true;
            BtnRefresh.IsEnabled = false;
            HintVersion.Visibility = Visibility.Collapsed;
            var previous = SelectedVersion;
            var work = Task.Run<(List<ServerCoreVersionOption> Versions, Exception? Error)>(() =>
            {
                try
                {
                    return (_catalog.GetGameVersions().ToList(), null);
                }
                catch (Exception ex)
                {
                    return (new List<ServerCoreVersionOption>(), ex);
                }
            });
            work.ContinueWith(task => ModBase.RunInUi(() =>
            {
                _loadingVersions = false;
                BtnRefresh.IsEnabled = true;
                var (versions, error) = task.Result;
                if (error is not null)
                {
                    HintVersion.Text = "获取版本列表失败：" + error.Message;
                    HintVersion.Visibility = Visibility.Visible;
                    return;
                }
                ComboMcVersion.Items.Clear();
                foreach (var version in versions)
                    ComboMcVersion.Items.Add(new MyComboBoxItem { Content = version.DisplayName, Tag = version.Id });
                var index = versions.FindIndex(v => v.Id == previous);
                ComboMcVersion.SelectedIndex = index >= 0 ? index : 0;
                LoadBuilds();
            }));
        }

        private void LoadBuilds()
        {
            if (!IsLoaded) return;
            var token = ++_buildLoadToken;
            var kind = SelectedCore;
            var version = SelectedVersion;
            var previous = (ComboBuild.SelectedItem as MyComboBoxItem)?.Tag as string;
            ComboBuild.Items.Clear();
            if (kind == ServerCoreKind.Vanilla || string.IsNullOrEmpty(version)) return;

            var work = Task.Run<(List<ServerCoreVersionOption> Options, Exception Error)>(() =>
            {
                try
                {
                    return (_catalog.GetBuilds(kind, version).ToList(), null);
                }
                catch (Exception ex)
                {
                    return (new List<ServerCoreVersionOption>(), ex);
                }
            });
            work.ContinueWith(task => ModBase.RunInUi(() =>
            {
                // 版本 / 核心切换后，旧请求可能后返回；只允许最后一次请求更新下拉框。
                if (token != _buildLoadToken) return;
                var (options, error) = task.Result;
                ComboBuild.Items.Clear();
                if (error is not null)
                {
                    ComboBuild.Items.Add(new MyComboBoxItem { Content = "获取失败：" + error.Message, IsEnabled = false });
                    ComboBuild.SelectedIndex = 0;
                    return;
                }
                foreach (var option in options)
                    ComboBuild.Items.Add(new MyComboBoxItem { Content = option.DisplayName, Tag = option.Id });
                var index = options.FindIndex(o => o.Id == previous);
                ComboBuild.SelectedIndex = index >= 0 ? index : 0;
            }));
        }

        private void StartInstall()
        {
            if (_installCombo.State == ModBase.LoadState.Loading) return;
            if (string.IsNullOrWhiteSpace(_root))
            {
                ModMain.Hint("请先选择服务器安装根目录！", ModMain.HintType.Red);
                return;
            }
            var name = TextName.Text.Trim();
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('>') || name.Contains('|'))
            {
                ModMain.Hint("服务器名称不能为空，且不能包含路径非法字符！", ModMain.HintType.Red);
                return;
            }
            var version = SelectedVersion;
            if (string.IsNullOrEmpty(version))
            {
                ModMain.Hint("请先选择 Minecraft 版本！", ModMain.HintType.Red);
                return;
            }

            var target = Path.Combine(_root, name);
            if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
            {
                ModMain.Hint("目标文件夹已存在且不为空，请换一个服务器名称！", ModMain.HintType.Red);
                return;
            }

            var build = (ComboBuild.SelectedItem as MyComboBoxItem)?.Tag as string;
            _pendingChoice = new ServerCoreChoice(SelectedCore, version,
                LoaderVersion: SelectedCore == ServerCoreKind.Fabric ? build : null,
                Build: SelectedCore is ServerCoreKind.Paper or ServerCoreKind.Purpur ? build : null);
            _pendingTarget = PathUtils.AddSlashSuffix(target);
            _pendingPlan = null;
            HintStatus.Visibility = Visibility.Collapsed;

            try
            {
                Directory.CreateDirectory(_pendingTarget);
                // 必须强制重启：LoaderCombo 不会重启已 Finished 的 LoaderDownload，
                // 复用同一页面连续下载第二个服务器时会直接跳过文件下载。
                _installCombo.Start(_pendingTarget, IsForceRestart: true);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "启动服务端下载失败");
                ModMain.Hint("启动下载失败：" + ex.Message, ModMain.HintType.Red);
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
                ModMain.Hint($"服务端 {server.Name} 下载完成，正在初始化……", ModMain.HintType.Green);
                ModMain.FrmMain.PageChange(FormMain.PageType.Launch);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "进入服务器管理页失败");
                ModMain.Hint("下载完成，但进入服务器管理页失败：" + ex.Message, ModMain.HintType.Red);
            }
        }
    }
}
