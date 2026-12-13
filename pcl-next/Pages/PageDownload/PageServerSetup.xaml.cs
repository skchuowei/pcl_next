using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using MeloongCore;
using MeloongCore.Wpf;
using PCLCS;
using PCL.Download.Servers;

namespace PCL
{
    /// <summary>
    /// 服务端下载后的配置向导：名称 / 备注、Java / 内存 / 世界存档 / 其他配置全部在一页，
    /// 下载完成后「保存配置」才可用；首启初始化由用户手动点击，不做自动初始化。
    /// </summary>
    public partial class PageServerSetup
    {
        private string? _target;
        private ServerCoreChoice? _choice;
        private ModServer? _server;
        private bool _saved;

        /// <summary>设计器 / 兜底构造（无服务端上下文，仅占位）。</summary>
        public PageServerSetup()
        {
            InitializeComponent();
            Init();
        }

        /// <summary>由下载页创建：携带目标目录与服务端核心选择。</summary>
        public PageServerSetup(string target, ServerCoreChoice? choice)
        {
            InitializeComponent();
            _target = target;
            _choice = choice;
            Init();
        }

        private void Init()
        {
            DisabledPageAnimControls.Add(BtnFinish);
            BtnFinish.Show = true;
            BtnFinish.IsEnabled = false; // 文件没下载完之前不允许保存

            BtnFinish.Click += (_, _) => SaveAndFinish();
            BtnBack.Click += (_, _) => BackToDownload();
            BtnImportJava.Click += (_, _) => ImportJava();
            BtnBrowseWorld.Click += (_, _) => BrowseWorld();
            BtnInitialize.Click += (_, _) => InitializeServer();
            ChkNewWorld.Change += (_, _) =>
            {
                var import = !ChkNewWorld.Checked;
                TextWorldPath.IsEnabled = import;
                BtnBrowseWorld.IsEnabled = import;
            };

            TextName.Text = "新服务器";
            TextMemMin.Text = "1024";
            TextMemMax.Text = "4096";
            TextPort.Text = "25565";
            TextMotd.Text = "A Minecraft Server";

            LoadJavaList();
            TryBindServer();
        }

        private void LoadJavaList()
        {
            ComboJava.Items.Clear();
            try
            {
                var list = Configs.JavaList.Get();
                foreach (var java in list)
                    ComboJava.Items.Add(new MyComboBoxItem { Content = java.ToString(), Tag = java });
                if (ComboJava.Items.Count > 0)
                    ComboJava.SelectedIndex = 0;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "加载 Java 列表失败");
            }
        }

        private void ImportJava()
        {
            try
            {
                ModJava.ManuallyImportJava();
                LoadJavaList();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "导入 Java 失败");
                ModMain.Hint("导入 Java 失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        private void BrowseWorld()
        {
            var folder = Dialogs.SelectFolder("选择要导入的世界文件夹", false).FirstOrDefault();
            if (!string.IsNullOrEmpty(folder))
                TextWorldPath.Text = folder;
        }

        /// <summary>
        /// 下载期间由下载页轮询回调：把真实进度写到状态条上。
        /// 下载是在后台跑的，但用户此刻看到的是本页，所以进度必须显示在这里，
        /// 只靠服务端页里的加载器进度条，用户根本看不到。
        /// </summary>
        public void OnDownloadProgress(double progress, string text)
        {
            if (_server is not null) return; // 已完成，别再覆盖完成文案
            var percent = Math.Round(Math.Clamp(progress, 0d, 1d) * 100d);
            ModBase.RunInUi(() =>
            {
                if (_server is not null) return;
                LabDownloadStatus.Text = $"{text} · 已完成 {percent:0}%";
            });
        }

        /// <summary>下载完成后由下载页回调，此时元数据已落盘，可绑定真实服务器。</summary>
        public void OnDownloadFinished(ModServer server)
        {
            _server = server;
            _target = server.Path;
            LabDownloadStatus.Text = "服务端文件已下载完成，确认下面的配置后点「保存配置」。";
            TryBindServer();

            // 配置项本来就在同一页，下载完成后直接解锁保存，不再需要“下一步”
            BtnFinish.IsEnabled = true;
            HintStep2.Text = "服务端文件已下载完成，按需调整配置，然后点「保存配置」。";
            HintStep2.Theme = MyHint.Themes.Blue;
            HintStep2.Visibility = Visibility.Visible;
        }

        private void TryBindServer()
        {
            if (!string.IsNullOrEmpty(_target))
            {
                _server ??= ModServer.Load(_target);
                if (_server is not null && string.IsNullOrWhiteSpace(TextName.Text))
                    TextName.Text = _server.Metadata.Name;
            }
        }

        /// <summary>Java 对象的 Folder 是 java.exe 所在 bin 目录；解析出可直接执行的 java.exe。</summary>
        private static string? ResolveJavaExe(object? java)
        {
            if (java is null) return null;
            var type = java.GetType();
            var folderProp = type.GetProperty("Folder");
            var pathProp = type.GetProperty("Path");
            var dir = folderProp?.GetValue(java)?.ToString();
            if (!string.IsNullOrWhiteSpace(dir))
            {
                var exe = Path.Combine(dir!, "java.exe");
                if (File.Exists(exe)) return exe;
                var parentExe = Path.Combine(dir!, "bin", "java.exe");
                if (File.Exists(parentExe)) return parentExe;
            }
            var path = pathProp?.GetValue(java)?.ToString();
            return File.Exists(path ?? "") ? path : null;
        }

        private bool ValidateConfig(out int memMin, out int memMax, out int port)
        {
            memMin = memMax = port = 0;
            if (!int.TryParse(TextMemMin.Text.Trim(), out memMin) || memMin < 512 || memMin > 65536 ||
                !int.TryParse(TextMemMax.Text.Trim(), out memMax) || memMax < memMin || memMax > 65536)
            {
                HintStep2.Text = "内存范围无效：最小 512 MB，最大不超过 65536 MB，且最大不能小于最小。";
                HintStep2.Visibility = Visibility.Visible;
                return false;
            }
            if (!int.TryParse(TextPort.Text.Trim(), out port) || port < 1 || port > 65535)
            {
                HintStep2.Text = "端口必须是 1-65535 之间的整数。";
                HintStep2.Visibility = Visibility.Visible;
                return false;
            }
            if (!ChkNewWorld.Checked && string.IsNullOrWhiteSpace(TextWorldPath.Text))
            {
                HintStep2.Text = "已选择导入存档，请先选择世界文件夹，或改回「新建世界」。";
                HintStep2.Visibility = Visibility.Visible;
                return false;
            }
            HintStep2.Visibility = Visibility.Collapsed;
            return true;
        }

        private void SaveAndFinish()
        {
            // 名称校验从原来的「下一步」搬到这里：现在没有分步，保存时统一校验
            var name = TextName.Text.Trim();
            if (string.IsNullOrWhiteSpace(name) ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.Contains('>') || name.Contains('|'))
            {
                HintStep1.Text = "名称不能为空，且不能包含路径非法字符。";
                HintStep1.Visibility = Visibility.Visible;
                return;
            }
            HintStep1.Visibility = Visibility.Collapsed;

            if (!ValidateConfig(out var memMin, out var memMax, out var port))
                return;

            var server = _server;
            if (server is null)
            {
                HintStep2.Text = "服务端文件尚未下载完成，请稍候再保存。";
                HintStep2.Visibility = Visibility.Visible;
                return;
            }

            try
            {
                // 名称 / 备注写入元数据；名称也作为显示名
                server.Metadata.Name = name;
                server.Metadata.MemoryMinMb = memMin;
                server.Metadata.MemoryMaxMb = memMax;
                server.Metadata.Port = port;

                var java = (ComboJava.SelectedItem as MyComboBoxItem)?.Tag;
                var javaExe = ResolveJavaExe(java);
                if (javaExe is not null)
                    server.Metadata.JavaPath = javaExe;
                server.Save();

                // server.properties
                var properties = ServerPropertiesFile.Load(server.Path + ServerLayout.PropertiesFileName);
                properties.Set("server-port", port);
                properties.Set("motd", TextMotd.Text.Trim());
                properties.Set("difficulty", (ComboDifficulty.SelectedItem as MyComboBoxItem)?.Tag?.ToString() ?? "easy");
                properties.Set("online-mode", ChkOnline.Checked);
                properties.Set("pvp", ChkPvp.Checked);
                properties.Save();

                ServerLayout.WriteStartScripts(server.Path, server.Metadata.Jar, new ServerLaunchSettings
                {
                    MemoryMinMb = memMin,
                    MemoryMaxMb = memMax,
                    JavaPath = server.Metadata.JavaPath,
                    Port = port,
                    Motd = TextMotd.Text.Trim()
                });

                // 世界存档：导入所选文件夹到服务器目录
                if (!ChkNewWorld.Checked)
                    CopyWorld(TextWorldPath.Text.Trim(), server.Path);

                _saved = true;
                HintStep2.Text = "配置已保存。服务器尚未初始化，点击下方「初始化服务器」手动完成。";
                HintStep2.Theme = MyHint.Themes.Blue;
                HintStep2.Visibility = Visibility.Visible;
                ModMain.Hint($"服务端 {name} 配置已保存。", ModMain.HintType.Green);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "保存服务端配置失败");
                HintStep2.Text = "保存失败：" + ex.Message;
                HintStep2.Visibility = Visibility.Visible;
            }
        }

        private static void CopyWorld(string source, string serverPath)
        {
            if (!Directory.Exists(source)) return;
            var levelName = Path.GetFileName(PathUtils.AddSlashSuffix(source));
            var target = Path.Combine(serverPath, levelName);
            if (PathUtils.IsSame(source, target)) return;
            if (Directory.Exists(target))
                Directory.Delete(target, true);
            CopyDirectory(source, target);
        }

        private static void CopyDirectory(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (var file in Directory.EnumerateFiles(source))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
            foreach (var dir in Directory.EnumerateDirectories(source))
                CopyDirectory(dir, Path.Combine(target, Path.GetFileName(PathUtils.AddSlashSuffix(dir))));
        }

        private void InitializeServer()
        {
            if (_server is null)
            {
                HintStep2.Text = "服务端尚未下载完成，请稍候。";
                HintStep2.Visibility = Visibility.Visible;
                return;
            }
            // 先保存配置再初始化（已保存则跳过重复写入）
            if (!_saved)
                SaveAndFinish();
            if (!_saved) return;

            BtnInitialize.IsEnabled = false;
            PanBusy.Visibility = Visibility.Visible;
            _ = Task.Run(async () =>
            {
                var result = await ModServerRuntime.StartAsync(_server, initializeOnly: true);
                ModBase.RunInUi(() =>
                {
                    PanBusy.Visibility = Visibility.Collapsed;
                    BtnInitialize.IsEnabled = true;
                    if (result.TimedOut)
                    {
                        HintStep2.Text = "初始化超时，请检查 Java 与端口后重试。";
                        HintStep2.Theme = MyHint.Themes.Red;
                        HintStep2.Visibility = Visibility.Visible;
                        return;
                    }
                    _server.Metadata.Initialized = true;
                    _server.Metadata.EulaAccepted = ServerLayout.IsEulaAccepted(_server.Path);
                    _server.Save();
                    HintStep2.Text = "初始化完成，可以进入服务器管理页启动服务器了。";
                    HintStep2.Theme = MyHint.Themes.Blue;
                    HintStep2.Visibility = Visibility.Visible;
                });
            });
        }

        private void BackToDownload()
        {
            try
            {
                ModMain.FrmDownloadLeft?.PageChange(FormMain.PageSubType.DownloadServer);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "从配置向导返回失败");
            }
        }
    }
}
