using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using MeloongCore;
using MeloongCore.Extensions;
using PCL.Download.Worlds;
using PCL.Download.Worlds.Translation;

namespace PCL
{
    /// <summary>存档详情 → 文字翻译：扫描并翻译当前存档中的中文文本。</summary>
    public partial class PageWorldTranslate
    {
        private CancellationTokenSource WorldCts;
        private bool WorldRunning;

        public PageWorldTranslate()
        {
            InitializeComponent();
            this.Loaded += (_, __) => RefreshWorld();
        }

        private static WorldSummary CurrentWorld => PageWorldLeft.World;

        /// <summary>刷新页头信息并复位扫描/翻译状态；翻译进行中时只更新页头。</summary>
        public void RefreshWorld()
        {
            if (!Dispatcher.CheckAccess())
            {
                ModBase.RunInUi(RefreshWorld);
                return;
            }
            if (this.LabWorldName is null)
                return;

            var world = CurrentWorld;
            if (world is null)
            {
                this.LabWorldName.Text = "存档：—";
                this.LabWorldInfo.Text = "请返回存档列表重新选择。";
                return;
            }

            this.LabWorldName.Text = "存档：" + world.DisplayName;
            var parts = new List<string> { world.Directory };
            if (!string.IsNullOrWhiteSpace(world.VersionName))
                parts.Add("版本 " + world.VersionName);
            if (world.SizeBytes > 0)
                parts.Add(StringUtils.FormatByteSize(world.SizeBytes));
            this.LabWorldInfo.Text = string.Join(" · ", parts);

            if (WorldRunning)
                return;

            this.LabWorldStatus.Text = "";
            this.TextWorldReport.Visibility = Visibility.Collapsed;
            this.TextWorldReport.Text = "";
            this.BarWorld.Value = 0;
            this.BarWorld.Maximum = 1;
            this.BtnScanWorld.IsEnabled = true;
            this.BtnTranslateWorld.IsEnabled = true;
        }

        private WorldTextOptions BuildOptions()
        {
            var Categories = WorldTextCategories.None;
            if (this.ChkWorldSigns.Checked) Categories |= WorldTextCategories.Signs;
            if (this.ChkWorldCommands.Checked) Categories |= WorldTextCategories.CommandBlocks;
            if (this.ChkWorldBooks.Checked) Categories |= WorldTextCategories.Books;
            if (this.ChkWorldItems.Checked) Categories |= WorldTextCategories.Items;
            if (this.ChkWorldEntities.Checked) Categories |= WorldTextCategories.Entities;
            if (this.ChkWorldScoreboard.Checked) Categories |= WorldTextCategories.Scoreboards;
            if (this.ChkWorldDataPacks.Checked) Categories |= WorldTextCategories.DataPacks;
            if (this.ChkWorldLevelText.Checked) Categories |= WorldTextCategories.LevelTexts;

            string Language = (this.ComboWorldLanguage.SelectedItem as MyComboBoxItem)?.Tag?.ToString() ?? "zh-Hans";
            return new WorldTextOptions
            {
                Categories = Categories,
                TargetLanguage = Language,
                CopyWorld = !this.ChkWorldInPlace.Checked,
                OutputSuffix = GetLanguageSuffix(Language)
            };
        }

        private static string GetLanguageSuffix(string Language) => Language.ToLowerInvariant() switch
        {
            "zh-hans" => "简体",
            "zh-hant" => "繁体",
            "en" => "英文",
            "ja" => "日文",
            "ko" => "韩文",
            _ => "翻译"
        };

        private static bool IsOfflineChinese(string Language)
            => Language is "zh-Hans" or "zh-Hant";

        private static string GetCategoryName(WorldTextCategory Category) => Category switch
        {
            WorldTextCategory.Sign => "告示牌",
            WorldTextCategory.CommandBlock => "命令方块",
            WorldTextCategory.Book => "成书",
            WorldTextCategory.Item => "物品",
            WorldTextCategory.Entity => "实体名",
            WorldTextCategory.Scoreboard => "计分板",
            WorldTextCategory.DataPack => "数据包",
            WorldTextCategory.LevelText => "界面文字",
            _ => Category.ToString()
        };

        /// <summary>校验当前存档与勾选；失败时提示并返回 false。</summary>
        private bool TryCheckWorld(WorldTextOptions Options)
        {
            var world = CurrentWorld;
            if (world is null || string.IsNullOrWhiteSpace(world.Directory))
            {
                ModMain.Hint("没有选中存档，请返回存档列表重新进入。", ModMain.HintType.Red);
                return false;
            }
            if (!Directory.Exists(world.Directory))
            {
                ModMain.Hint("存档文件夹不存在，可能已被移动或删除。", ModMain.HintType.Red);
                return false;
            }
            if (Options.Categories == WorldTextCategories.None)
            {
                ModMain.Hint("请至少勾选一类要翻译的内容。", ModMain.HintType.Red);
                return false;
            }
            var Warnings = new List<string>();
            if (!WorldTextScanner.ValidateWorld(world.Directory, Warnings))
            {
                ModMain.Hint(Warnings.FirstOrDefault() ?? "这不是一个有效的 Java 版存档文件夹。", ModMain.HintType.Red);
                return false;
            }
            return true;
        }

        private async void BtnScanWorld_Click(object sender, MouseButtonEventArgs e)
        {
            if (WorldRunning)
                return;
            var world = CurrentWorld;
            WorldTextOptions Options = BuildOptions();
            if (!TryCheckWorld(Options))
                return;

            this.BtnScanWorld.IsEnabled = false;
            this.LabWorldStatus.Text = "正在扫描存档……";
            this.TextWorldReport.Visibility = Visibility.Collapsed;
            try
            {
                WorldScanResult Result = await Task.Run(() => WorldTextScanner.Scan(world!.Directory, Options));
                var Lines = new List<string> { $"扫描结果：共找到 {Result.Total} 条可翻译文本。" };
                foreach (WorldTextCategory Category in Enum.GetValues<WorldTextCategory>())
                {
                    if (!Result.Counts.TryGetValue(Category, out int Count) || Count <= 0)
                        continue;
                    Lines.Add($"　{GetCategoryName(Category)}：{Count} 条");
                }
                if (Result.Total == 0)
                    Lines.Add("　这个存档里没有检测到所选类别的中文文本。");
                if (Result.Samples.Count > 0)
                {
                    Lines.Add("");
                    Lines.Add("示例：");
                    foreach (var Item in Result.Samples.Take(12))
                        Lines.Add($"　[{GetCategoryName(Item.Category)}] {Item.Location}{Environment.NewLine}　　{Item.Original}");
                }
                if (Result.Warnings.Count > 0)
                {
                    Lines.Add("");
                    Lines.Add("提示：");
                    foreach (string Warning in Result.Warnings.Take(5))
                        Lines.Add("　" + Warning);
                    if (Result.Warnings.Count > 5)
                        Lines.Add($"　……另有 {Result.Warnings.Count - 5} 条提示，详见日志。");
                }
                this.TextWorldReport.Text = string.Join(Environment.NewLine, Lines);
                this.TextWorldReport.Visibility = Visibility.Visible;
                this.TextWorldReport.ScrollToHome();
                this.LabWorldStatus.Text = Result.Total > 0
                    ? $"扫描完成，共 {Result.Total} 条。确认无误后可点击「开始翻译」。"
                    : "扫描完成，没有需要翻译的内容。";
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "扫描存档文字失败");
                this.LabWorldStatus.Text = "扫描失败：" + ex.Message;
                ModMain.Hint("扫描存档文字失败：" + ex.Message, ModMain.HintType.Red);
            }
            finally
            {
                this.BtnScanWorld.IsEnabled = true;
            }
        }

        private async void BtnTranslateWorld_Click(object sender, MouseButtonEventArgs e)
        {
            if (WorldRunning)
                return;
            var world = CurrentWorld;
            WorldTextOptions Options = BuildOptions();
            if (!TryCheckWorld(Options))
                return;

            string LanguageName = GetLanguageSuffix(Options.TargetLanguage);
            string CommandNote = IsOfflineChinese(Options.TargetLanguage)
                ? ""
                : Environment.NewLine + Environment.NewLine + "注意：命令方块命令与数据包函数只支持简繁离线互转，选择其它语言时会跳过这两类内容。";
            if (!Options.CopyWorld)
            {
                if (ModMain.MyMsgBox($"将直接修改这个存档：{Environment.NewLine}{world!.Directory}{Environment.NewLine}{Environment.NewLine}建议先备份存档。是否继续？{CommandNote}", "存档文字翻译", "继续", "取消") != 1)
                    return;
            }
            else if (ModMain.MyMsgBox($"将复制出一份存档并翻译其中的文字，原存档不会被修改。{Environment.NewLine}{Environment.NewLine}目标语言：{LanguageName}{CommandNote}", "存档文字翻译", "开始", "取消") != 1)
                return;

            ITextTranslator Translator;
            try
            {
                Translator = TranslatorFactory.Create(Options.TargetLanguage, Options.SourceLanguage);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "创建翻译器失败");
                ModMain.Hint("无法创建翻译器：" + ex.Message, ModMain.HintType.Red);
                return;
            }

            WorldRunning = true;
            WorldCts = new CancellationTokenSource();
            SetBusy(true);
            this.TextWorldReport.Visibility = Visibility.Collapsed;
            this.LabWorldStatus.Text = "正在准备……";

            var Progress = new Progress<WorldTranslationProgress>(P =>
            {
                this.LabWorldStatus.Text = $"{P.Stage}　　{P.Done} / {P.Total}";
                this.BarWorld.Maximum = Math.Max(1, P.Total);
                this.BarWorld.Value = Math.Min(P.Done, P.Total);
            });

            try
            {
                WorldTranslationReport Report = await Task.Run(
                    async () => await WorldTextScanner.TranslateAsync(world!.Directory, Options, Translator, Progress, WorldCts.Token),
                    WorldCts.Token);

                this.TextWorldReport.Text = BuildReportText(Report);
                this.TextWorldReport.Visibility = Visibility.Visible;
                this.TextWorldReport.ScrollToHome();
                if (Report.Failed > 0)
                {
                    this.LabWorldStatus.Text = $"翻译完成：成功 {Report.Translated} 条，失败 {Report.Failed} 条。";
                    ModMain.Hint($"存档文字翻译完成，但有 {Report.Failed} 条失败，详见报告。", ModMain.HintType.Red);
                }
                else
                {
                    this.LabWorldStatus.Text = $"翻译完成：共处理 {Report.Total} 条，已翻译 {Report.Translated} 条。";
                    ModMain.Hint("存档文字翻译完成。", ModMain.HintType.Green);
                }
                if (!string.IsNullOrWhiteSpace(Report.OutputWorld) && Directory.Exists(Report.OutputWorld))
                    ModBase.OpenExplorer(Report.OutputWorld);
                // 副本会出现在存档列表里，顺手刷新一下
                ModMain.FrmInstanceWorld?.RefreshAll();
            }
            catch (OperationCanceledException)
            {
                this.LabWorldStatus.Text = "翻译已取消。已写入的部分可能仍保留在副本中。";
                ModMain.Hint("存档文字翻译已取消。", ModMain.HintType.Blue);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "翻译存档文字失败");
                this.LabWorldStatus.Text = "翻译失败：" + ex.Message;
                ModMain.Hint("翻译存档文字失败：" + ex.Message, ModMain.HintType.Red);
            }
            finally
            {
                WorldRunning = false;
                WorldCts?.Dispose();
                WorldCts = null;
                SetBusy(false);
            }
        }

        private void BtnCancelWorld_Click(object sender, MouseButtonEventArgs e)
        {
            if (!WorldRunning || WorldCts is null)
                return;
            this.LabWorldStatus.Text = "正在取消……";
            WorldCts.Cancel();
        }

        private void SetBusy(bool Busy)
        {
            this.BtnScanWorld.IsEnabled = !Busy;
            this.BtnTranslateWorld.IsEnabled = !Busy;
            this.BarWorld.Visibility = Busy ? Visibility.Visible : Visibility.Collapsed;
            this.BtnCancelWorld.Visibility = Busy ? Visibility.Visible : Visibility.Collapsed;
            if (!Busy)
            {
                this.BarWorld.Value = 0;
                this.BarWorld.Maximum = 1;
            }
        }

        private static string BuildReportText(WorldTranslationReport Report)
        {
            var Lines = new List<string>
            {
                $"总计 {Report.Total} 条，已翻译 {Report.Translated} 条，无需翻译 {Report.Unchanged} 条，失败 {Report.Failed} 条。",
                "「无需翻译」包含本来就是目标语言（例如繁转简时原文已是简体）的文本。"
            };
            if (Report.Skipped > 0)
                Lines.Add($"已跳过 {Report.Skipped} 条命令类文本（命令方块命令与数据包函数只支持简繁离线互转）。");
            if (!string.IsNullOrWhiteSpace(Report.OutputWorld))
                Lines.Add("输出存档：" + Report.OutputWorld);
            if (Report.Samples.Count > 0)
            {
                Lines.Add("");
                Lines.Add("翻译示例：");
                foreach (var Item in Report.Samples.Take(15))
                {
                    Lines.Add($"　[{GetCategoryName(Item.Category)}] {Item.Original}");
                    Lines.Add($"　　→ {Item.Translation}");
                }
            }
            if (Report.Failures.Count > 0)
            {
                Lines.Add("");
                Lines.Add("失败条目：");
                foreach (string Failure in Report.Failures.Take(20))
                    Lines.Add("　" + Failure);
            }
            if (Report.Warnings.Count > 0)
            {
                Lines.Add("");
                Lines.Add("提示：");
                foreach (string Warning in Report.Warnings.Take(5))
                    Lines.Add("　" + Warning);
                if (Report.Warnings.Count > 5)
                    Lines.Add($"　……另有 {Report.Warnings.Count - 5} 条提示，详见日志。");
            }
            return string.Join(Environment.NewLine, Lines);
        }
    }
}
