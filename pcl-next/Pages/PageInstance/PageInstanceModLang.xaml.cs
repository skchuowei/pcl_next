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

        public PageInstanceModLang()
        {
            InitializeComponent();
            this.ComboProvider.SelectedIndex = 0;
            this.BtnScan.Click += (_, __) => Reload();
            this.BtnStart.Click += (_, __) => StartTranslate();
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
            this.PanList.Children.Clear();
            this.BtnStart.IsEnabled = false;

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
                $"将处理 {work.Count} 个 Mod 的英文语言文件，机器翻译后写回原 jar。\n\n" +
                "· 原 jar 会先备份到实例的 PCL\\ModLangBackup 下。\n" +
                "· 写回会改变 jar 的哈希值，服务器完整性校验可能不通过。\n" +
                "· 翻译需要联网，耗时取决于 Mod 数量。\n\n继续？",
                "开始 Mod 汉化", "开始", "取消", IsWarn: true);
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

            _busy = true;
            this.BtnStart.IsEnabled = false;
            this.BtnScan.IsEnabled = false;
            var handle = ModMain.MyMsgProgress("Mod 汉化", "正在准备翻译通道……", "相同的句子会复用本地缓存，第二次汉化会快很多。");

            Task.Run(() =>
            {
                ModLangRunResult result = null;
                string error = null;
                try
                {
                    result = ModLangService.Translate(instance, work, options, (p, s) => handle.Report(p, s), CancellationToken.None);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    Logger.Error(ex, "Mod 汉化任务失败");
                }

                ModBase.RunInUi(() =>
                {
                    handle.Finish();
                    _busy = false;
                    this.BtnScan.IsEnabled = true;
                    Reload();
                    if (error is not null)
                    {
                        ModMain.MyMsgBox("汉化失败：" + error + "\n\n已写入的 jar 会由写回逻辑自动回滚。", "Mod 汉化失败", IsWarn: true);
                        return;
                    }

                    ModMain.MyMsgBox(result.Summary, "Mod 汉化完成", "打开备份文件夹", "确定", Button1Action: OpenBackup);
                    ModMain.Hint($"汉化完成：{result.ModsTranslated} 个 Mod，{result.StringsTranslated} 条译文。", ModMain.HintType.Green);
                });
            });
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
                "彩蛋会把 MC 本体与所有带 lzh.json 的 Mod 的文言文（繁体汉字）逐条转成简体，写为 zh_cn.json。\n\n" +
                "· 会覆盖这些 Mod 已有的中文语言文件。\n" +
                "· MC 本体 jar 若被多个实例共享，所有使用该版本的实例都会受影响。\n" +
                "· 原 jar 会先备份到实例的 PCL\\ModLangBackup 下。\n\n继续？",
                "文言文彩蛋", "开始转换", "取消", IsWarn: true);
            if (choice != 1)
                return;

            _busy = true;
            this.BtnStart.IsEnabled = false;
            this.BtnScan.IsEnabled = false;
            this.BtnWenyan.IsEnabled = false;
            var handle = ModMain.MyMsgProgress("文言文彩蛋", "正在寻找文言语言文件……", "繁转简使用系统内置的字符映射，不联网。");

            Task.Run(() =>
            {
                ModLangRunResult result = null;
                string error = null;
                try
                {
                    result = ModLangService.ApplyWenyan(instance, (p, s) => handle.Report(p, s), CancellationToken.None);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    Logger.Error(ex, "文言文彩蛋任务失败");
                }

                ModBase.RunInUi(() =>
                {
                    handle.Finish();
                    _busy = false;
                    this.BtnScan.IsEnabled = true;
                    this.BtnWenyan.IsEnabled = true;
                    Reload();
                    if (error is not null)
                    {
                        ModMain.MyMsgBox("文言转换失败：" + error, "文言文彩蛋", IsWarn: true);
                        return;
                    }

                    ModMain.MyMsgBox(result.Summary, "文言文彩蛋完成", "打开备份文件夹", "确定", Button1Action: OpenBackup);
                    ModMain.Hint("文言彩蛋完成：在游戏里选择「简体中文」查看效果。", ModMain.HintType.Green);
                });
            });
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
