using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MeloongCore;
using MeloongCore.Wpf;
using Microsoft.VisualBasic;

namespace PCL
{
    /// <summary>
    /// 设置 → 扩展 页。
    /// 只做声明式扩展的「安装 / 启用 / 卸载 / 展示」，不执行任何扩展包内代码；
    /// 外部工具必须经用户在本页二次确认后，才由这里发起进程启动。
    /// </summary>
    public partial class PageSetupExt
    {

        private bool _PageSetupExt_Loaded_IsLoaded = false;

        public PageSetupExt()
        {
            InitializeComponent();
            this.Loaded += PageSetupExt_Loaded;
            this.CheckExtAllowCode.Change += (sender, user) => CheckExtAllowCode_Change((object)sender, (bool)user);
        }

        private void PageSetupExt_Loaded(object sender, RoutedEventArgs e)
        {
            this.PanBack.ScrollToHome();
            if (_PageSetupExt_Loaded_IsLoaded)
            {
                Refresh();
                return;
            }
            _PageSetupExt_Loaded_IsLoaded = true;
            ModAnimation.AniControlEnabled += 1;
            try
            {
                Refresh();
            }
            finally
            {
                ModAnimation.AniControlEnabled -= 1;
            }
        }

        /// <summary>
        /// 重新扫描扩展目录并刷新界面。每次进入本页都重扫一次：
        /// 用户手动往目录里丢包后，不需要重启启动器就能看到。
        /// </summary>
        public void Refresh()
        {
            try
            {
                // 本页的 GitHub 访问设置可能刚被改过：让下一次请求重新读令牌 / 镜像 / 超时
                ModGitHub.ReloadConfig();
                if (!ExtStore.IsInitialized)
                    ExtStore.Initialize();
                else
                    ExtStore.Reload();
                RefreshSummary();
                RefreshCodeSection();
                RefreshExtList();
                RefreshToolList();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "刷新扩展页失败");
            }
        }

        private void RefreshSummary()
        {
            int total = ExtStore.Records.Count;
            int active = ExtStore.Records.Count(r => r.IsActive);
            this.LabExtSummary.Text = $"扩展目录：{ExtStore.RootDir}（已安装 {total} 个，生效 {active} 个）";
            this.LabExtMirror.Text = ExtRuntime.MirrorBase.Length > 0
                ? $"镜像源：{ExtRuntime.MirrorBase}（来自扩展 {ExtRuntime.MirrorSource}）"
                : "镜像源：使用内置 BMCLAPI（没有已启用的扩展声明镜像）";
            this.LabExtHotfix.Text = OfficialHotfixManager.StatusText;
        }

        /// <summary>刷新「代码级扩展」区块的开关状态与加载统计。</summary>
        private void RefreshCodeSection()
        {
            bool safe = MixinHost.SafeMode;
            bool allow = MixinHost.AllowCode;
            int codeTotal = ExtStore.Records.Count(r => r.Manifest is not null && r.Manifest.IsCodeLevel);
            int loaded = MixinHost.LoadedCount;

            this.CheckExtAllowCode.SetChecked(allow, false);
            this.CheckExtAllowCode.IsEnabled = !safe;

            if (safe)
            {
                this.LabExtCodeStatus.Text = "代码扩展状态：本次以 --safe-ext 启动，全部代码扩展被跳过。";
            }
            else if (!allow)
            {
                this.LabExtCodeStatus.Text = codeTotal > 0
                    ? $"代码扩展状态：未启用（已安装 {codeTotal} 个 L1 扩展，均未加载）。"
                    : "代码扩展状态：未启用。";
            }
            else
            {
                this.LabExtCodeStatus.Text = $"代码扩展状态：已启用，已加载 {loaded} 个（共 {codeTotal} 个 L1 扩展）。";
            }
        }

        private void CheckExtAllowCode_Change(object sender, bool user)
        {
            if (!user)
                return;
            bool target = this.CheckExtAllowCode.Checked;
            if (target)
            {
                if (ModMain.MyMsgBox(
                        "开启后，已安装的 L1 扩展里的程序集会被加载并给启动器打补丁。" + Constants.vbCrLf +
                        "它们拥有与你相同的权限：可以修改启动器的任何行为，也可能读取你的账号信息与文件。" + Constants.vbCrLf + Constants.vbCrLf +
                        "只在你确认扩展来源可信时开启。确定继续吗？",
                        "开启代码扩展", Button2: "取消", IsWarn: true) != 1)
                {
                    this.CheckExtAllowCode.SetChecked(false, false);
                    return;
                }
                Settings.Set("UiExtAllowCode", true);
                MixinHost.Sync(ExtStore.Records);
                ModMain.Hint("已开启代码扩展", ModMain.HintType.Green, false);
            }
            else
            {
                Settings.Set("UiExtAllowCode", false);
                MixinHost.UnloadAll("用户关闭代码扩展");
                ModMain.Hint("已关闭代码扩展，已加载的补丁全部撤销", ModMain.HintType.Blue, false);
            }
            Refresh();
        }

        private void RefreshExtList()
        {
            this.PanExtList.Children.Clear();
            if (ExtStore.Records.Count == 0)
            {
                this.PanExtList.Children.Add(BuildHint(
                    "还没有安装扩展。点「安装扩展包…」选择 .pclnx，或把扩展文件夹放进扩展目录后点「刷新」。"));
                return;
            }
            foreach (var record in ExtStore.Records)
                this.PanExtList.Children.Add(BuildExtRow(record));
        }

        private void RefreshToolList()
        {
            this.PanToolList.Children.Clear();
            if (ExtRuntime.Tools.Count == 0)
            {
                this.PanToolList.Children.Add(BuildHint(
                    "当前没有已启用扩展提供外部工具。声明 external.tool 的扩展会在这里列出，运行时需要你的二次确认。"));
                return;
            }
            foreach (var binding in ExtRuntime.Tools)
                this.PanToolList.Children.Add(BuildToolRow(binding));
        }

        private static TextBlock BuildHint(string text)
        {
            return new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 20,
                FontSize = 12,
                Opacity = 0.6
            };
        }

        private FrameworkElement BuildExtRow(ExtRecord record)
        {
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            string status = record.Manifest is null ? "不可用" : record.Enabled ? "已启用" : "已禁用";
            text.Children.Add(new TextBlock
            {
                FontSize = 14,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Text = $"{record.DisplayName}  {record.DisplayVersion}  [{status}]" +
                       (record.Manifest is not null && record.Manifest.IsCodeLevel ? "  [代码级]" : "")
            });

            var detail = new TextBlock
            {
                FontSize = 12,
                Opacity = 0.6,
                Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18
            };
            if (!string.IsNullOrEmpty(record.Error))
            {
                detail.Text = "无法使用：" + record.Error;
            }
            else
            {
                var parts = new List<string> { "id：" + record.Id };
                if (!string.IsNullOrEmpty(record.Manifest.Description))
                    parts.Add(record.Manifest.Description);
                if (record.Manifest.Extensions.Count > 0)
                    parts.Add("扩展点：" + string.Join("、", record.Manifest.Extensions));
                if (record.Manifest.HasHotfix)
                {
                    var hotfix = record.Manifest.Hotfix;
                    parts.Add(hotfix.IsCompatibleWith(ModBase.VersionCode)
                        ? $"官方补丁：{hotfix.Title}（已生效 {hotfix.Libraries.Count} 条库替换）"
                        : $"官方补丁：{hotfix.Title}（不适用于当前 Next，要求 {hotfix.RangeText}）");
                }
                if (record.Manifest.IsCodeLevel)
                {
                    var state = MixinHost.GetState(record.Id);
                    if (!string.IsNullOrEmpty(state.Error))
                        parts.Add("代码级：加载失败（" + state.Error + "）");
                    else if (state.Loaded)
                        parts.Add($"代码级：已加载，patch {state.Patched} 个方法");
                    else if (MixinHost.SafeMode)
                        parts.Add("代码级：未加载（本次 --safe-ext 启动已跳过）");
                    else
                        parts.Add(MixinHost.AllowCode ? "代码级：未加载" : "代码级：未加载（代码扩展未开启）");
                }
                var pending = record.Manifest.PendingPoints.ToList();
                if (pending.Count > 0)
                    parts.Add("未生效：" + string.Join("、", pending) + "（需 E2 宿主）");
                if (!string.IsNullOrEmpty(record.InstallAt))
                    parts.Add("安装于 " + record.InstallAt);
                detail.Text = string.Join("  ·  ", parts);
            }
            text.Children.Add(detail);
            Grid.SetColumn(text, 0);
            grid.Children.Add(text);

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(buttons, 1);

            var toggle = new MyButton
            {
                Text = record.Enabled ? "禁用" : "启用",
                MinWidth = 72,
                Padding = new Thickness(13, 5, 13, 5),
                Margin = new Thickness(8, 0, 0, 0),
                ColorType = record.Enabled ? MyButton.ColorState.Normal : MyButton.ColorState.Highlight
            };
            toggle.Click += (_, __) => ToggleExt(record.Id);
            buttons.Children.Add(toggle);

            var remove = new MyButton
            {
                Text = "卸载",
                MinWidth = 72,
                Padding = new Thickness(13, 5, 13, 5),
                Margin = new Thickness(8, 0, 0, 0),
                ColorType = MyButton.ColorState.Red
            };
            remove.Click += (_, __) => RemoveExt(record.Id);
            buttons.Children.Add(remove);

            grid.Children.Add(buttons);
            return grid;
        }

        private FrameworkElement BuildToolRow(ExtToolBinding binding)
        {
            var record = binding.Record;
            var tool = binding.Tool;

            var grid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1d, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            text.Children.Add(new TextBlock
            {
                FontSize = 14,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Text = $"{tool.Name}  （来自 {record.DisplayName}）"
            });
            text.Children.Add(new TextBlock
            {
                FontSize = 12,
                Opacity = 0.6,
                Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap,
                LineHeight = 18,
                Text = string.IsNullOrEmpty(tool.Description)
                    ? $"包内路径：{tool.Path}"
                    : $"{tool.Description}  ·  包内路径：{tool.Path}"
            });
            Grid.SetColumn(text, 0);
            grid.Children.Add(text);

            var run = new MyButton
            {
                Text = "运行",
                MinWidth = 72,
                Padding = new Thickness(13, 5, 13, 5),
                Margin = new Thickness(8, 0, 0, 0),
                ColorType = MyButton.ColorState.Normal
            };
            run.Click += (_, __) => RunTool(binding);
            Grid.SetColumn(run, 1);
            grid.Children.Add(run);

            return grid;
        }

        private void ToggleExt(string id)
        {
            var record = ExtStore.Records.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
            if (record is null)
                return;
            if (record.Manifest is null)
            {
                ModMain.MyMsgBox("该扩展的清单不可用，无法启用：" + Constants.vbCrLf + record.Error, "扩展不可用", IsWarn: true);
                return;
            }
            bool target = !record.Enabled;
            if (!ExtStore.SetEnabled(id, target))
                return;
            ModMain.Hint($"已{(target ? "启用" : "禁用")}扩展 {record.DisplayName}", ModMain.HintType.Green, false);
            Refresh();
        }

        private void RemoveExt(string id)
        {
            var record = ExtStore.Records.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
            if (record is null)
                return;
            if (ModMain.MyMsgBox(
                    $"确定要卸载扩展「{record.DisplayName}」吗？" + Constants.vbCrLf +
                    "扩展目录会被删除；若目录仍被扩展占用，将在下次启动时清理。启动器的其它数据不受影响。",
                    "卸载确认", Button2: "取消", IsWarn: true) != 1)
                return;
            if (!ExtStore.Uninstall(id))
            {
                ModMain.MyMsgBox("卸载失败。请确认没有程序正在占用该扩展目录后重试。", "卸载失败", IsWarn: true);
                return;
            }
            ModMain.Hint("扩展已卸载", ModMain.HintType.Green, false);
            Refresh();
        }

        private void RunTool(ExtToolBinding binding)
        {
            string path = ExtStore.ResolveToolPath(binding.Record, binding.Tool, out string error);
            if (path is null)
            {
                ModMain.MyMsgBox(error, "无法运行工具", IsWarn: true);
                return;
            }
            string arguments = binding.Tool.Args;
            if (ModMain.MyMsgBox(
                    "即将运行由第三方扩展提供的外部程序：" + Constants.vbCrLf +
                    path + Constants.vbCrLf +
                    "参数：" + (string.IsNullOrEmpty(arguments) ? "（无）" : arguments) + Constants.vbCrLf + Constants.vbCrLf +
                    "外部程序拥有与你相同的权限，运行后果由你自行承担。确定继续吗？",
                    "运行外部程序", Button2: "取消", IsWarn: true) != 1)
                return;
            try
            {
                ModBase.StartProcess(path, arguments);
                ModMain.Hint($"已启动扩展工具 {binding.Tool.Name}", ModMain.HintType.Green, false);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, $"启动扩展工具失败：{path} {arguments}");
                ModMain.MyMsgBox("启动失败：" + ex.Message, "启动失败", IsWarn: true);
            }
        }

        private void InstallExt(string path)
        {
            if (string.IsNullOrEmpty(path))
                return;
            try
            {
                string id = ExtStore.Install(path);
                ModMain.Hint("扩展已安装：" + id, ModMain.HintType.Green, false);
                Refresh();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, $"安装扩展失败：{path}");
                ModMain.MyMsgBox("安装失败：" + Constants.vbCrLf + ex.Message, "扩展安装失败", IsWarn: true);
            }
        }

        private void BtnExtInstall_Click(object sender, MouseButtonEventArgs e)
        {
            var files = Dialogs.SelectFile("选择扩展包", false, filter: new[]
            {
                (new[] { ExtStore.PackageExtension }, "PCL Next 扩展包 (.pclnx)"),
                (new[] { "zip" }, "ZIP 压缩包 (.zip)")
            });
            string file = files is null ? null : files.FirstOrDefault();
            InstallExt(file);
        }

        private void BtnExtInstallFolder_Click(object sender, MouseButtonEventArgs e)
        {
            var folders = Dialogs.SelectFolder("选择扩展文件夹（内含 plugin.json）", false);
            string folder = folders is null ? null : folders.FirstOrDefault();
            InstallExt(folder);
        }

        private void BtnExtRefresh_Click(object sender, MouseButtonEventArgs e)
        {
            Refresh();
            ModMain.Hint("扩展目录已重新扫描", ModMain.HintType.Blue, false);
        }

        private void BtnExtFolder_Click(object sender, MouseButtonEventArgs e)
        {
            try
            {
                DirectoryUtils.Create(ExtStore.RootDir);
                ModBase.StartProcess("explorer.exe", "\"" + PathUtils.RemoveSlashSuffix(ExtStore.RootDir) + "\"");
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "打开扩展目录失败");
                ModMain.MyMsgBox("打开扩展目录失败：" + ex.Message, "打开失败", IsWarn: true);
            }
        }
    }
}
