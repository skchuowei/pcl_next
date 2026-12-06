using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using MeloongCore;
using PCL.Download;

namespace PCL
{
    /// <summary>
    /// 实例的 Mod 汉化页：扫描 jar 内的英文语言文件，机器翻译后写回 zh_cn；
    /// 右下角 § 连点 5 次解锁文言文彩蛋。
    /// </summary>
    public partial class PageInstanceModLang
    {
        private List<ModLangMod> _mods = new();
        private int _totalJars;
        private int _scanToken;
        private bool _hasScan;
        private bool _busy;
        private int _eggClicks;
        private DateTime _eggLastClick;
        private ModLangSession _session;
        private ModLoader.LoaderCombo<bool> _activeTask;

        public PageInstanceModLang()
        {
            InitializeComponent();
            this.ComboProvider.SelectedIndex = 0;
            this.BtnScan.Click += (_, __) => Reload();
            this.BtnStart.Click += (_, __) => StartTranslate();
            this.BtnRepack.Click += (_, __) => StartRepack();
            this.BtnPreview.Click += (_, __) => ShowPreview();
            this.BtnOpenBackup.Click += (_, __) => OpenBackup();
            this.BtnWenyan.Click += (_, __) => StartWenyan();
            this.CheckOverwrite.Change += (_, __) =>
            {
                if (_hasScan && !_busy)
                    RenderScan();
            };
            this.CheckDisabled.Change += (_, __) => Reload();
            this.Loaded += (_, __) => Reload();
        }

        /// <summary>供侧栏刷新按钮调用。</summary>
        public void RefreshAll() => Reload();

        private void Reload()
        {
            if (!Dispatcher.CheckAccess())
            {
                ModBase.RunInUi(Reload);
                return;
            }
            if (_busy)
                return;

            int token = ++_scanToken;
            _hasScan = false;
            _mods = new List<ModLangMod>();
            _totalJars = 0;
            ClearSession();
            this.PanList.Children.Clear();
            this.BtnStart.IsEnabled = false;
            this.BtnWenyan.IsEnabled = true;

            var instance = PageInstanceLeft.Instance;
            if (instance is null)
            {
                this.LabInstance.Text = "当前实例：未选择";
                this.LabSummary.Text = "请先在版本选择里选中一个实例。";
                this.LabEmpty.Text = "未选择实例。";
                this.Load.State.LoadingState = MyLoading.MyLoadingState.Stop;
                return;
            }

            this.LabInstance.Text = "当前实例：" + instance.Name;
            if (!instance.Modable)
            {
                this.LabSummary.Text = "当前实例没有安装 Mod 加载器（Forge / NeoForge / Fabric / Quilt），无法进行 Mod 汉化。";
                this.LabEmpty.Text = "该实例不支持 Mod。";
                this.Load.State.LoadingState = MyLoading.MyLoadingState.Stop;
                return;
            }

            string modsFolder = ModLangService.GetModsFolder(instance);
            if (!Directory.Exists(modsFolder))
            {
                this.LabSummary.Text = "当前实例还没有 mods 文件夹。";
                this.LabEmpty.Text = "没有找到 mods 文件夹。";
                this.Load.State.LoadingState = MyLoading.MyLoadingState.Stop;
                return;
            }

            bool includeDisabled = this.CheckDisabled.Checked;
            this.Load.State.LoadingState = MyLoading.MyLoadingState.Run;
            this.Load.Text = "正在扫描 Mod 语言文件";
            this.LabSummary.Text = "正在扫描 jar 内的语言文件……";
            this.LabEmpty.Text = "正在扫描……";

            Task.Run(() =>
            {
                List<ModLangMod> mods = null;
                int total = 0;
                string error = null;
                try
                {
                    mods = ModLangService.Scan(instance, includeDisabled);
                    total = ModLangService.CountModJars(instance);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    Logger.Warn(ex, "扫描 Mod 语言文件失败");
                }

                ModBase.RunInUi(() => ApplyScan(instance, token, mods, total, error));
            });
        }

        private void ApplyScan(ModMinecraft.McInstance instance, int token, List<ModLangMod> mods, int total, string error)
        {
            if (token != _scanToken || !ReferenceEquals(PageInstanceLeft.Instance, instance))
                return;

            this.Load.State.LoadingState = MyLoading.MyLoadingState.Stop;
            if (error is not null)
            {
                this.LabSummary.Text = "扫描失败：" + error;
                this.LabEmpty.Text = "扫描失败，请查看 Log1.txt。";
                ModMain.Hint("扫描 Mod 语言文件失败：" + error, ModMain.HintType.Red);
                return;
            }

            _mods = mods ?? new List<ModLangMod>();
            _totalJars = total;
            _hasScan = true;
            RenderScan();
        }

        private void RenderScan()
        {
            bool overwrite = this.CheckOverwrite.Checked;
            int pending = _mods.Count(m => m.HasSource && m.Sources.Any(s => overwrite || !s.TargetExists));
            int withZh = _mods.Count(m => m.HasSource && !overwrite && m.Sources.All(s => s.TargetExists));
            int lzh = _mods.Count(m => m.HasLzh);
            this.LabSummary.Text = $"共 {_totalJars} 个 jar，{_mods.Count} 个含语言文件：{pending} 个待汉化，{withZh} 个已有简体中文，{lzh} 个含文言文。";
            this.BtnStart.IsEnabled = pending > 0;

            this.PanList.Children.Clear();
            if (_mods.Count == 0)
            {
                this.LabEmpty.Text = "没有 Mod 含英文语言文件。";
                return;
            }

            this.LabEmpty.Text = "";
            var ordered = _mods
                .OrderByDescending(m => m.HasSource && m.Sources.Any(s => overwrite || !s.TargetExists))
                .ThenBy(m => m.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            int shown = 0;
            foreach (var mod in ordered)
            {
                if (shown >= 200)
                    break;
                shown++;

                string prefix = mod.FileName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase) ? "已禁用 · " : "";
                int sourceCount = mod.Sources.Count;
                int keyCount = mod.Sources.Where(s => s.KeyCount > 0).Sum(s => s.KeyCount);
                string status;
                if (!mod.HasSource)
                {
                    status = "没有英文语言文件";
                }
                else if (!overwrite && mod.Sources.All(s => s.TargetExists))
                {
                    status = $"已含简体中文，跳过 · {sourceCount} 个文件 / {keyCount} 条";
                }
                else
                {
                    status = $"待汉化 · {sourceCount} 个文件 / {keyCount} 条";
                }
                if (mod.HasLzh)
                    status += $" · 文言 {mod.LzhKeyCount} 条";

                var item = new MyListItem
                {
                    Title = mod.FileName,
                    Info = prefix + status,
                    Logo = mod.HasSource ? ModBase.Logo.IconButtonList : ModBase.Logo.IconButtonInfo,
                    LogoScale = 0.85,
                    Height = 54,
                    MinPaddingRight = 16,
                    IsScaleAnimationEnabled = false,
                    ToolTip = mod.FullPath,
                    Tag = mod,
                };
                this.PanList.Children.Add(item);
            }

            if (ordered.Count > shown)
            {
                this.PanList.Children.Add(new System.Windows.Controls.TextBlock
                {
                    Text = $"……还有 {ordered.Count - shown} 个 Mod 未显示，汉化仍会全部处理。",
                    Opacity = 0.55,
                    FontSize = 12,
                    Margin = new Thickness(4, 8, 0, 0),
                });
            }
        }

        private void StartTranslate()
        {
            if (_busy)
                return;
            var instance = PageInstanceLeft.Instance;
            if (instance is null || !instance.Modable)
            {
                ModMain.Hint("当前实例不可用。", ModMain.HintType.Red);
                return;
            }
            if (!_hasScan || _mods.Count == 0)
            {
                ModMain.Hint("没有可汉化的 Mod，请先重新扫描。");
                return;
            }

            bool overwrite = this.CheckOverwrite.Checked;
            var work = _mods.Where(m => m.Sources.Any(s => overwrite || !s.TargetExists)).ToList();
            if (work.Count == 0)
            {
                ModMain.Hint("所有 Mod 都已含简体中文。勾选「覆盖已有」可强制重翻。");
                return;
            }

            int choice = ModMain.MyMsgBox(
                $"将先整理 {work.Count} 个 Mod 的全部英文词条，再统一翻译；翻译阶段不会写 jar。\n\n" +
                "· 整理完成后会按全局去重，相同的英文只翻译一次。\n" +
                "· 翻译结果会显示在「翻译对照表」中，可逐条修改。\n" +
                "· 点「按当前译文重新打包 jar」时才会备份并写回。\n" +
                "· 任务会进入任务管理器，期间不能启动游戏。\n\n继续？",
                "Mod 汉化", "开始整理", "取消", IsWarn: true);
            if (choice != 1)
                return;

            var options = new ModLangOptions
            {
                Provider = this.ComboProvider.SelectedIndex switch
                {
                    1 => ModLangProvider.Bing,
                    2 => ModLangProvider.MyMemory,
                    _ => ModLangProvider.Auto,
                },
                OverwriteExisting = overwrite,
                IncludeDisabled = this.CheckDisabled.Checked,
            };

            BeginBusy();
            ClearSession();
            this.LabPreviewSummary.Text = "正在整理全部 Mod 词条，随后统一翻译……";
            ModLangSession resultSession = null;
            RunBackgroundTask("Mod 汉化：整理并翻译", task =>
            {
                CancellationToken cancellationToken = task.CreateCancellationToken();
                task.Progress = 0d;
                resultSession = ModLangService.CollectSession(instance, work, options, (p, _) =>
                {
                    task.Progress = Math.Clamp(p, 0d, 0.12d);
                }, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();
                ModLangService.TranslateSession(resultSession, (p, _) =>
                {
                    task.Progress = Math.Clamp(p, 0.12d, 1d);
                }, cancellationToken);
            }, loader => OnTranslateTaskFinished(loader, resultSession));
        }

        private void OnTranslateTaskFinished(ModLoader.LoaderBase loader, ModLangSession session)
        {
            EndBusy();
            if (loader.State == ModBase.LoadState.Finished && session is not null)
            {
                ShowSession(session);
                ModMain.Hint($"词条整理与翻译完成：{session.ModCount} 个 Mod，{session.TranslatableCount} 条可编辑译文。", ModMain.HintType.Green);
                return;
            }

            if (loader.State == ModBase.LoadState.Canceled)
            {
                ModMain.Hint("Mod 汉化任务已取消。", ModMain.HintType.Blue);
                return;
            }

            string error = loader.Error?.Message ?? "未知错误";
            Logger.Error(loader.Error, $"Mod 汉化任务失败：{error}");
            ModMain.MyMsgBox("整理/翻译失败：" + error, "Mod 汉化失败", IsWarn: true);
        }

        private void StartRepack()
        {
            if (_busy)
                return;
            if (_session is null || _session.Entries.Count == 0)
            {
                ModMain.Hint("还没有可重新打包的翻译结果，请先整理并翻译。");
                return;
            }

            int choice = ModMain.MyMsgBox(
                $"将按当前对照表中的译文重新打包 {_session.ModCount} 个 Mod 的 jar。\n\n" +
                "· 未填写译文的条目会保留英文。\n" +
                "· 会先备份原 jar，再写回 zh_cn。\n" +
                "· 任务会进入任务管理器，期间不能启动游戏。\n\n继续？",
                "重新打包 jar", "开始打包", "取消", IsWarn: true);
            if (choice != 1)
                return;

            BeginBusy();
            ModLangRunResult result = null;
            RunBackgroundTask("Mod 汉化：重新打包 jar", task =>
            {
                CancellationToken cancellationToken = task.CreateCancellationToken();
                task.Progress = 0d;
                result = ModLangService.ApplySession(_session, (p, _) => task.Progress = Math.Clamp(p, 0d, 0.98d), cancellationToken);
            }, loader => OnRepackTaskFinished(loader, result));
        }

        private void OnRepackTaskFinished(ModLoader.LoaderBase loader, ModLangRunResult result)
        {
            EndBusy();
            if (loader.State == ModBase.LoadState.Finished && result is not null)
            {
                this.LabPreviewSummary.Text = $"已按当前译文重新打包：{result.ModsTranslated} 个 Mod，{result.FilesWritten} 个语言文件，{result.StringsTranslated} 条译文。";
                ModMain.MyMsgBox(result.Summary, "Mod 汉化重新打包完成", "打开备份文件夹", "确定", Button1Action: OpenBackup);
                ModMain.Hint($"重新打包完成：{result.ModsTranslated} 个 Mod，{result.StringsTranslated} 条译文。", ModMain.HintType.Green);
                return;
            }

            if (loader.State == ModBase.LoadState.Canceled)
            {
                ModMain.Hint("重新打包任务已取消。", ModMain.HintType.Blue);
                return;
            }

            string error = loader.Error?.Message ?? "未知错误";
            Logger.Error(loader.Error, $"Mod 汉化重新打包失败：{error}");
            ModMain.MyMsgBox("重新打包失败：" + error, "Mod 汉化失败", IsWarn: true);
        }

        private void ShowPreview()
        {
            this.CardPreview.Visibility = Visibility.Visible;
            this.CardPreview.BringIntoView();
            if (_session is null)
            {
                ModMain.Hint("还没有整理词条。点「整理并统一翻译」后，这里会出现可编辑对照表。", ModMain.HintType.Blue);
            }
        }

        private void ShowSession(ModLangSession session)
        {
            _session = session;
            var rows = session.Entries.Where(e => e.Translatable).ToList();
            this.ListPreview.ItemsSource = rows;
            this.CardPreview.Visibility = Visibility.Visible;
            this.LabPreviewSummary.Text = rows.Count > 0
                ? $"{session.ModCount} 个 Mod，{rows.Count} 条可编辑译文（共 {session.Entries.Count} 条词条）。直接修改右列后重新打包。"
                : $"没有需要机器翻译的英文词条（共 {session.Entries.Count} 条）。";
            if (session.Failures.Count > 0)
                this.LabPreviewSummary.Text += $"\n有 {session.Failures.Count} 个语言文件读取失败，详见日志。";
            this.BtnRepack.IsEnabled = rows.Count > 0;
            this.BtnStart.IsEnabled = true;
        }

        private void ClearSession()
        {
            _session = null;
            this.ListPreview.ItemsSource = null;
            this.CardPreview.Visibility = Visibility.Visible;
            this.LabPreviewSummary.Text = "尚未整理。点击「整理并统一翻译」后，这里会列出全部可编辑词条。";
            this.BtnRepack.IsEnabled = false;
        }

        private void BeginBusy()
        {
            _busy = true;
            ModLangService.SetBusy(true);
            this.BtnScan.IsEnabled = false;
            this.BtnStart.IsEnabled = false;
            this.BtnRepack.IsEnabled = false;
            this.BtnWenyan.IsEnabled = false;
        }

        private void EndBusy()
        {
            _busy = false;
            ModLangService.SetBusy(false);
            this.BtnScan.IsEnabled = true;
            this.BtnWenyan.IsEnabled = true;
            this.BtnStart.IsEnabled = _hasScan;
            this.BtnRepack.IsEnabled = _session is not null && this._session.TranslatableCount > 0;
        }

        private void RunBackgroundTask(string name, Action<ModLoader.LoaderTask<bool, bool>> workload,
            Action<ModLoader.LoaderBase> finished)
        {
            var task = new ModLoader.LoaderTask<bool, bool>(name, loader =>
            {
                try
                {
                    workload(loader);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
            });
            var combo = new ModLoader.LoaderCombo<bool>(name, new ModLoader.LoaderBase[] { task });
            combo.OnStateChanged = loader =>
            {
                if (loader.State is ModBase.LoadState.Finished or ModBase.LoadState.Failed or ModBase.LoadState.Canceled)
                    finished(loader);
            };
            _activeTask = combo;
            ModLoader.LoaderTaskbarAdd(combo);
            combo.Start(false);
            ModMain.FrmMain?.BtnExtraDownload?.ShowRefresh();
        }

        private void OpenBackup()
        {
            if (!Dispatcher.CheckAccess())
            {
                ModBase.RunInUi(OpenBackup);
                return;
            }
            var instance = PageInstanceLeft.Instance;
            if (instance is null)
                return;

            try
            {
                string root = ModLangService.GetBackupRoot(instance);
                Directory.CreateDirectory(root);
                string latest = Directory.EnumerateDirectories(root)
                    .OrderByDescending(p => Path.GetFileName(p), StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault();
                ModBase.OpenExplorer(latest ?? root);
            }
            catch (Exception ex)
            {
                ModMain.Hint("打开备份文件夹失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        private void StartWenyan()
        {
            if (_busy)
                return;
            var instance = PageInstanceLeft.Instance;
            if (instance is null || !instance.Modable)
            {
                ModMain.Hint("当前实例不可用。", ModMain.HintType.Red);
                return;
            }

            int choice = ModMain.MyMsgBox(
                "彩蛋会把带 lzh.json 的 Mod 的文言文（繁体汉字）逐条转成简体，写为 zh_cn.json；MC 1.17+ 本体会生成 PCL_ModLang_Vanilla 资源包并尝试自动启用。\n\n" +
                "· 会覆盖这些 Mod 已有的中文语言文件；资源包会覆盖原版中文文本。\n" +
                "· 原 jar、资源包和 options.txt 会先备份到实例的 PCL\\ModLangBackup 下。\n" +
                "· 任务会进入任务管理器，期间不能启动游戏。\n\n继续？",
                "文言文彩蛋", "开始转换", "取消", IsWarn: true);
            if (choice != 1)
                return;

            BeginBusy();
            ModLangRunResult result = null;
            RunBackgroundTask("文言文彩蛋：繁转简", task =>
            {
                CancellationToken cancellationToken = task.CreateCancellationToken();
                task.Progress = 0d;
                result = ModLangService.ApplyWenyan(instance, (p, _) => task.Progress = Math.Clamp(p, 0d, 0.98d), cancellationToken);
            }, loader => OnWenyanTaskFinished(loader, result));
        }

        private void OnWenyanTaskFinished(ModLoader.LoaderBase loader, ModLangRunResult result)
        {
            EndBusy();
            if (loader.State == ModBase.LoadState.Finished && result is not null)
            {
                Reload();
                ModMain.MyMsgBox(result.Summary, "文言文彩蛋完成", "打开备份文件夹", "确定", Button1Action: OpenBackup);
                ModMain.Hint("文言彩蛋完成：在游戏里选择「简体中文」查看效果。", ModMain.HintType.Green);
                return;
            }

            if (loader.State == ModBase.LoadState.Canceled)
            {
                ModMain.Hint("文言文彩蛋任务已取消。", ModMain.HintType.Blue);
                return;
            }

            string error = loader.Error?.Message ?? "未知错误";
            Logger.Error(loader.Error, $"文言文彩蛋任务失败：{error}");
            ModMain.MyMsgBox("文言转换失败：" + error, "文言文彩蛋", IsWarn: true);
        }

        private void LabEgg_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            e.Handled = true;
            if ((DateTime.Now - _eggLastClick).TotalSeconds > 3d)
                _eggClicks = 0;
            _eggLastClick = DateTime.Now;
            _eggClicks++;
            if (_eggClicks < 5)
            {
                this.LabEgg.Opacity = Math.Min(0.9d, 0.18d + _eggClicks * 0.12d);
                return;
            }

            _eggClicks = 0;
            this.LabEgg.Text = "§ 已解锁";
            this.LabEgg.Opacity = 0.5d;
            this.CardWenyan.Visibility = Visibility.Visible;
            ModMain.Hint("文言文彩蛋已解锁：把文言语言文件转成简体中文。", ModMain.HintType.Green);
        }
    }
}
