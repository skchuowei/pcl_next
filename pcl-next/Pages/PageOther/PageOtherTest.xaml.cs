using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using MeloongCore;
using MeloongCore.Wpf;
using PCL.Download.Worlds;
using PCL.Download.Worlds.Translation;

namespace PCL
{
    public partial class PageOtherTest
    {

        private ModNet.LoaderDownload DownloadTask;
        private DispatcherTimer StatusTimer;
        private string CurrentTarget;

        public PageOtherTest()
        {
            InitializeComponent();
            this.TextFolder.Text = GetDefaultDownloadFolder();
        }

        #region 自定义下载

        /// <summary>
        /// 从事件或命令行发起的自定义下载入口。
        /// </summary>
        public static void StartCustomDownload(string Url, string FileName, string Folder = null)
        {
            if (string.IsNullOrWhiteSpace(Url))
            {
                ModMain.Hint("自定义下载失败：下载地址不能为空。", ModMain.HintType.Red);
                return;
            }
            ModBase.RunInUi(() =>
            {
                try
                {
                    ModMain.FrmMain.PageChange(new FormMain.PageStackData { Page = FormMain.PageType.Other }, FormMain.PageSubType.OtherTest);
                    if (ModMain.FrmOtherTest is null)
                    {
                        ModMain.Hint("无法打开百宝箱页面，自定义下载已取消。", ModMain.HintType.Red);
                        return;
                    }
                    ModMain.FrmOtherTest.StartDownload(Url, FileName, Folder);
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "打开自定义下载页面失败");
                    ModMain.Hint("无法打开百宝箱页面，自定义下载已取消。", ModMain.HintType.Red);
                }
            });
        }

        private void StartDownload(string Url, string FileName, string Folder)
        {
            this.TextUrl.Text = Url;
            if (!string.IsNullOrWhiteSpace(FileName))
                this.TextFileName.Text = FileName;
            if (!string.IsNullOrWhiteSpace(Folder))
                this.TextFolder.Text = Folder;
            BeginDownload();
        }

        private void BtnStartDownload_Click(object sender, MouseButtonEventArgs e)
        {
            BeginDownload();
        }

        private void BtnCancelDownload_Click(object sender, MouseButtonEventArgs e)
        {
            if (DownloadTask is null || DownloadTask.State != ModBase.LoadState.Loading)
                return;
            this.LabStatus.Text = "正在取消下载……";
            DownloadTask.Cancel();
        }

        private void BtnSelectFolder_Click(object sender, MouseButtonEventArgs e)
        {
            try
            {
                string Folder = Dialogs.SelectFolder("选择下载文件的保存位置", false, this.TextFolder.Text).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(Folder))
                    this.TextFolder.Text = Folder;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "选择下载保存文件夹失败");
                ModMain.Hint("无法打开文件夹选择窗口。", ModMain.HintType.Red);
            }
        }

        private void BtnOpenFolder_Click(object sender, MouseButtonEventArgs e)
        {
            string Folder = string.IsNullOrWhiteSpace(CurrentTarget) ? this.TextFolder.Text.Trim() : Path.GetDirectoryName(CurrentTarget);
            if (string.IsNullOrEmpty(Folder) || !Directory.Exists(Folder))
            {
                ModMain.Hint("保存文件夹不存在。", ModMain.HintType.Blue);
                return;
            }
            ModBase.OpenExplorer(Folder);
        }

        private void BeginDownload()
        {
            if (DownloadTask is not null && DownloadTask.State == ModBase.LoadState.Loading)
            {
                ModMain.Hint("已有下载任务正在进行，请等待完成或先取消。", ModMain.HintType.Blue);
                return;
            }

            string Url = this.TextUrl.Text.Trim();
            if (!TryGetHttpUri(Url, out Uri Link))
            {
                ModMain.Hint("请输入以 http:// 或 https:// 开头的下载直链。", ModMain.HintType.Red);
                this.TextUrl.Focus();
                return;
            }

            string Folder = this.TextFolder.Text.Trim();
            if (string.IsNullOrWhiteSpace(Folder))
            {
                Folder = GetDefaultDownloadFolder();
                this.TextFolder.Text = Folder;
            }
            try
            {
                Directory.CreateDirectory(Folder);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "创建自定义下载文件夹失败");
                ModMain.Hint("无法创建保存文件夹：" + ex.Message, ModMain.HintType.Red);
                return;
            }

            string FileName = this.TextFileName.Text.Trim();
            if (string.IsNullOrWhiteSpace(FileName))
                FileName = GuessFileName(Link);
            FileName = SanitizeFileName(FileName);
            if (string.IsNullOrWhiteSpace(FileName))
            {
                ModMain.Hint("无法从链接中识别文件名，请手动填写。", ModMain.HintType.Red);
                this.TextFileName.Focus();
                return;
            }

            string Target = Path.Combine(Folder, FileName);
            if (File.Exists(Target))
            {
                if (ModMain.MyMsgBox($"目标位置已存在同名文件：{Environment.NewLine}{Target}{Environment.NewLine}{Environment.NewLine}是否覆盖？", "自定义下载", "覆盖", "取消") != 1)
                    return;
                try
                {
                    File.Delete(Target);
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "覆盖已有文件失败");
                    ModMain.Hint("无法覆盖已有文件：" + ex.Message, ModMain.HintType.Red);
                    return;
                }
            }

            CurrentTarget = Target;
            Logger.Info($"[自定义下载] 开始：{Url} → {Target}");
            var FileTask = new ModNet.NetFile(new[] { Url }, Target) { LocalName = FileName };
            DownloadTask = new ModNet.LoaderDownload("自定义下载", new List<ModNet.NetFile> { FileTask });
            DownloadTask.OnStateChangedUi += DownloadTask_OnStateChangedUi;

            this.TextUrl.IsEnabled = false;
            this.TextFolder.IsEnabled = false;
            this.TextFileName.IsEnabled = false;
            this.BtnSelectFolder.IsEnabled = false;
            this.BtnStartDownload.Visibility = Visibility.Collapsed;
            this.BtnCancelDownload.Visibility = Visibility.Visible;
            this.BtnOpenFolder.Visibility = Visibility.Collapsed;
            this.LoadDownload.Visibility = Visibility.Visible;
            this.LoadDownload.Text = "正在下载 " + FileName;
            this.LoadDownload.State = DownloadTask;
            this.LabStatus.Text = "正在连接服务器……";
            StartStatusTimer();
            DownloadTask.Start();
        }

        private void DownloadTask_OnStateChangedUi(ModLoader.LoaderBase Loader, ModBase.LoadState NewState, ModBase.LoadState OldState)
        {
            if (NewState == ModBase.LoadState.Loading)
                return;
            StatusTimer?.Stop();
            this.LoadDownload.Visibility = Visibility.Collapsed;
            this.BtnCancelDownload.Visibility = Visibility.Collapsed;
            this.BtnStartDownload.Visibility = Visibility.Visible;
            this.TextUrl.IsEnabled = true;
            this.TextFolder.IsEnabled = true;
            this.TextFileName.IsEnabled = true;
            this.BtnSelectFolder.IsEnabled = true;

            switch (NewState)
            {
                case ModBase.LoadState.Finished:
                    {
                        string SizeText = "";
                        try
                        {
                            if (CurrentTarget is not null && File.Exists(CurrentTarget))
                                SizeText = $"（{StringUtils.FormatByteSize(new FileInfo(CurrentTarget).Length)}）";
                        }
                        catch
                        {
                        }
                        this.LabStatus.Text = $"下载完成{SizeText}：{CurrentTarget}";
                        ModMain.Hint("自定义下载完成。", ModMain.HintType.Green);
                        this.BtnOpenFolder.Visibility = Visibility.Visible;
                        break;
                    }
                case ModBase.LoadState.Failed:
                    {
                        string Message = Loader?.Error?.Message ?? "未知错误";
                        this.LabStatus.Text = "下载失败：" + Message;
                        ModMain.Hint("自定义下载失败：" + Message, ModMain.HintType.Red);
                        break;
                    }
                case ModBase.LoadState.Canceled:
                    {
                        this.LabStatus.Text = "下载已取消。";
                        ModMain.Hint("自定义下载已取消。", ModMain.HintType.Blue);
                        break;
                    }
            }
            DownloadTask = null;
        }

        private void StartStatusTimer()
        {
            if (StatusTimer is null)
            {
                StatusTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
                StatusTimer.Tick += (_, __) => RefreshDownloadStatus();
            }
            StatusTimer.Start();
        }

        private void RefreshDownloadStatus()
        {
            ModNet.LoaderDownload Task = DownloadTask;
            if (Task is null)
            {
                StatusTimer?.Stop();
                return;
            }
            ModNet.NetFile File = Task.Files.FirstOrDefault();
            if (File is null)
                return;
            long Done = File.DownloadDone;
            long Total = File.FileSize > 0L ? File.FileSize : -1L;
            long Speed = Math.Max(0L, File.Speed);
            string Progress = Total > 0L
                ? $"{StringUtils.FormatByteSize(Done)} / {StringUtils.FormatByteSize(Total)}"
                : StringUtils.FormatByteSize(Done);
            this.LabStatus.Text = $"{Progress}　　{StringUtils.FormatByteSize(Speed)}/s";
        }

        private static string GetDefaultDownloadFolder()
        {
            string Downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            if (Directory.Exists(Downloads))
                return Downloads;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "PCL Next 下载");
        }

        private static bool TryGetHttpUri(string Url, out Uri Link)
        {
            if (!System.Uri.TryCreate(Url, UriKind.Absolute, out Link))
                return false;
            return Link.Scheme == System.Uri.UriSchemeHttp || Link.Scheme == System.Uri.UriSchemeHttps;
        }

        private static string GuessFileName(Uri Uri)
        {
            // 优先级：URL 路径段文件名 → 查询参数中的文件名（rscd / response-content-disposition / filename）→ 兜底。
            // GitHub release-assets 等签名直链的路径段是 blob GUID，真实文件名藏在
            // rscd=attachment; filename=xxx.apk 查询参数里；只取 LocalPath 会得到无扩展名的裸 GUID。
            string FromPath() => Uri.UnescapeDataString(Path.GetFileName(Uri.LocalPath));
            string FromQuery() => GuessFileNameFromQuery(Uri.Query);

            string PathName = FromPath();
            if (HasFileExtension(PathName))
                return PathName;
            string QueryName = FromQuery();
            if (!string.IsNullOrWhiteSpace(QueryName))
                return QueryName;
            return string.IsNullOrWhiteSpace(PathName) ? "download.bin" : PathName;
        }

        /// <summary>判断文件名是否带有可识别的扩展名（形如 name.ext）。</summary>
        private static bool HasFileExtension(string Name)
        {
            if (string.IsNullOrWhiteSpace(Name)) return false;
            int Dot = Name.LastIndexOf('.');
            return Dot > 0 && Dot < Name.Length - 1;
        }

        /// <summary>
        /// 从查询字符串中解析文件名，支持 <c>filename=xxx</c>、<c>rscd=attachment; filename=xxx</c>、
        /// <c>response-content-disposition=attachment; filename=xxx</c> 等形式，均做 URL 解码。
        /// </summary>
        private static string GuessFileNameFromQuery(string Query)
        {
            if (string.IsNullOrWhiteSpace(Query)) return "";
            foreach (string Segment in Query.TrimStart('?').Split('&'))
            {
                int Eq = Segment.IndexOf('=');
                string Key = Eq < 0 ? Segment : Segment[..Eq];
                string Value = Eq < 0 ? "" : Segment[(Eq + 1)..];
                if (!Key.StartsWith("rscd", StringComparison.OrdinalIgnoreCase) &&
                    !Key.StartsWith("response-content-disposition", StringComparison.OrdinalIgnoreCase) &&
                    !Key.StartsWith("filename", StringComparison.OrdinalIgnoreCase))
                    continue;
                string Decoded;
                try { Decoded = Uri.UnescapeDataString(Value); }
                catch { Decoded = Value; }
                string FileName = ExtractFileNameFromDisposition(Decoded);
                if (!string.IsNullOrWhiteSpace(FileName))
                    return FileName;
            }
            return "";
        }

        /// <summary>
        /// 从 <c>attachment; filename="xxx.apk"</c> 或裸文件名中提取最后一段文件名；
        /// 去掉引号、分号之后的参数与路径分隔符。
        /// </summary>
        private static string ExtractFileNameFromDisposition(string Disposition)
        {
            if (string.IsNullOrWhiteSpace(Disposition)) return "";
            string Name = Disposition;
            int Semicolon = Name.IndexOf(';');
            if (Semicolon >= 0) Name = Name[(Semicolon + 1)..];
            int Eq = Name.IndexOf('=');
            if (Eq >= 0) Name = Name[(Eq + 1)..];
            Name = Name.Trim().Trim('"', '\'');
            Name = Path.GetFileName(Name.Replace('/', '\\'));
            return HasFileExtension(Name) ? Name : "";
        }

        private static string SanitizeFileName(string Name)
        {
            if (string.IsNullOrWhiteSpace(Name))
                return "";
            Name = Name.Trim();
            foreach (char C in Path.GetInvalidFileNameChars())
                Name = Name.Replace(C, '_');
            Name = Name.Trim('.', ' ');
            if (Name == "." || Name == "..")
                return "";
            return Name;
        }

        #endregion

        #region 存档文字翻译

        private CancellationTokenSource WorldCts;
        private bool WorldRunning;

        private void BtnSelectWorld_Click(object sender, MouseButtonEventArgs e)
        {
            try
            {
                string World = Dialogs.SelectFolder("选择要翻译文字的存档文件夹（包含 level.dat）", false, this.TextWorldPath.Text).FirstOrDefault();
                if (string.IsNullOrWhiteSpace(World))
                    return;
                this.TextWorldPath.Text = World;
                this.LabWorldStatus.Text = "";
                this.TextWorldReport.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "选择存档文件夹失败");
                ModMain.Hint("无法打开文件夹选择窗口。", ModMain.HintType.Red);
            }
        }

        private WorldTextOptions BuildWorldOptions()
        {
            var Categories = WorldTextCategories.None;
            if (this.ChkWorldSigns.Checked) Categories |= WorldTextCategories.Signs;
            if (this.ChkWorldCommands.Checked) Categories |= WorldTextCategories.CommandBlocks;
            if (this.ChkWorldBooks.Checked) Categories |= WorldTextCategories.Books;
            if (this.ChkWorldItems.Checked) Categories |= WorldTextCategories.Items;
            if (this.ChkWorldEntities.Checked) Categories |= WorldTextCategories.Entities;
            if (this.ChkWorldScoreboard.Checked) Categories |= WorldTextCategories.Scoreboards;

            string Language = (this.ComboWorldLanguage.SelectedItem as MyComboBoxItem)?.Tag?.ToString() ?? "zh-Hans";
            return new WorldTextOptions
            {
                Categories = Categories,
                TargetLanguage = Language,
                CopyWorld = !this.ChkWorldInPlace.Checked,
                OutputSuffix = GetWorldLanguageSuffix(Language)
            };
        }

        private static string GetWorldLanguageSuffix(string Language) => Language.ToLowerInvariant() switch
        {
            "zh-hans" => "简体",
            "zh-hant" => "繁体",
            "en" => "英文",
            "ja" => "日文",
            "ko" => "韩文",
            _ => "翻译"
        };

        /// <summary>校验存档路径与类别勾选，失败时给出提示并返回 false。</summary>
        private bool TryCheckWorld(string World, WorldTextOptions Options)
        {
            if (string.IsNullOrWhiteSpace(World))
            {
                ModMain.Hint("请先选择要翻译的存档文件夹。", ModMain.HintType.Red);
                this.TextWorldPath.Focus();
                return false;
            }
            if (!Directory.Exists(World))
            {
                ModMain.Hint("存档文件夹不存在，请重新选择。", ModMain.HintType.Red);
                return false;
            }
            if (Options.Categories == WorldTextCategories.None)
            {
                ModMain.Hint("请至少勾选一类要翻译的内容。", ModMain.HintType.Red);
                return false;
            }
            var Warnings = new List<string>();
            if (!WorldTextScanner.ValidateWorld(World, Warnings))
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
            string World = this.TextWorldPath.Text.Trim();
            WorldTextOptions Options = BuildWorldOptions();
            if (!TryCheckWorld(World, Options))
                return;

            this.BtnScanWorld.IsEnabled = false;
            this.LabWorldStatus.Text = "正在扫描存档……";
            this.TextWorldReport.Visibility = Visibility.Collapsed;
            try
            {
                WorldScanResult Result = await Task.Run(() => WorldTextScanner.Scan(World, Options));
                var Lines = new List<string>
                {
                    $"扫描结果：共找到 {Result.Total} 条可翻译文本。"
                };
                foreach (WorldTextCategory Category in Enum.GetValues<WorldTextCategory>())
                {
                    if (!Result.Counts.TryGetValue(Category, out int Count) || Count <= 0)
                        continue;
                    Lines.Add($"　{GetWorldCategoryName(Category)}：{Count} 条");
                }
                if (Result.Total == 0)
                    Lines.Add("　这个存档里没有检测到所选类别的中文文本。");
                if (Result.Samples.Count > 0)
                {
                    Lines.Add("");
                    Lines.Add("示例：");
                    foreach (var Item in Result.Samples.Take(12))
                        Lines.Add($"　[{GetWorldCategoryName(Item.Category)}] {Item.Location}{Environment.NewLine}　　{Item.Original}");
                }
                if (Result.Warnings.Count > 0)
                {
                    Lines.Add("");
                    Lines.Add("提示：");
                    foreach (string Warning in Result.Warnings.Take(10))
                        Lines.Add("　" + Warning);
                }
                this.TextWorldReport.Text = string.Join(Environment.NewLine, Lines);
                this.TextWorldReport.Visibility = Visibility.Visible;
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
            string World = this.TextWorldPath.Text.Trim();
            WorldTextOptions Options = BuildWorldOptions();
            if (!TryCheckWorld(World, Options))
                return;

            string LanguageName = GetWorldLanguageSuffix(Options.TargetLanguage);
            if (!Options.CopyWorld)
            {
                if (ModMain.MyMsgBox($"将直接修改这个存档：{Environment.NewLine}{World}{Environment.NewLine}{Environment.NewLine}建议先备份存档。是否继续？", "存档文字翻译", "继续", "取消") != 1)
                    return;
            }
            else if (ModMain.MyMsgBox($"将复制出一份存档并翻译其中的文字，原存档不会被修改。{Environment.NewLine}{Environment.NewLine}目标语言：{LanguageName}{Environment.NewLine}是否继续？", "存档文字翻译", "开始", "取消") != 1)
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
            SetWorldBusy(true);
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
                    async () => await WorldTextScanner.TranslateAsync(World, Options, Translator, Progress, WorldCts.Token),
                    WorldCts.Token);

                this.TextWorldReport.Text = BuildWorldReportText(Report);
                this.TextWorldReport.Visibility = Visibility.Visible;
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
                SetWorldBusy(false);
            }
        }

        private void BtnCancelWorld_Click(object sender, MouseButtonEventArgs e)
        {
            if (!WorldRunning || WorldCts is null)
                return;
            this.LabWorldStatus.Text = "正在取消……";
            WorldCts.Cancel();
        }

        private void SetWorldBusy(bool Busy)
        {
            this.BtnScanWorld.IsEnabled = !Busy;
            this.BtnTranslateWorld.IsEnabled = !Busy;
            this.BtnSelectWorld.IsEnabled = !Busy;
            this.TextWorldPath.IsEnabled = !Busy;
            this.BarWorld.Visibility = Busy ? Visibility.Visible : Visibility.Collapsed;
            this.BtnCancelWorld.Visibility = Busy ? Visibility.Visible : Visibility.Collapsed;
            if (!Busy)
            {
                this.BarWorld.Value = 0;
                this.BarWorld.Maximum = 1;
            }
        }

        private static string GetWorldCategoryName(WorldTextCategory Category) => Category switch
        {
            WorldTextCategory.Sign => "告示牌",
            WorldTextCategory.CommandBlock => "命令方块",
            WorldTextCategory.Book => "成书",
            WorldTextCategory.Item => "物品",
            WorldTextCategory.Entity => "实体名",
            WorldTextCategory.Scoreboard => "计分板",
            _ => Category.ToString()
        };

        private static string BuildWorldReportText(WorldTranslationReport Report)
        {
            var Lines = new List<string>
            {
                $"总计 {Report.Total} 条，已翻译 {Report.Translated} 条，无需翻译 {Report.Unchanged} 条，失败 {Report.Failed} 条。"
            };
            if (!string.IsNullOrWhiteSpace(Report.OutputWorld))
                Lines.Add("输出存档：" + Report.OutputWorld);
            if (Report.Samples.Count > 0)
            {
                Lines.Add("");
                Lines.Add("翻译示例：");
                foreach (var Item in Report.Samples.Take(15))
                {
                    Lines.Add($"　[{GetWorldCategoryName(Item.Category)}] {Item.Original}");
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
                foreach (string Warning in Report.Warnings.Take(10))
                    Lines.Add("　" + Warning);
            }
            return string.Join(Environment.NewLine, Lines);
        }

        #endregion

        public static void Jrrp()
        {
            ModMain.Hint("为便于维护，开源内容中不包含百宝箱功能……");
        }
        public static void RubbishClear()
        {
            ModMain.Hint("为便于维护，开源内容中不包含百宝箱功能……");
        }
        #region 内存优化

        private void BtnMemoryOptimize_Click(object sender, MouseButtonEventArgs e)
        {
            ModBase.RunInThread(() => MemoryOptimize(true));
        }

        /// <summary>
        /// 内存优化入口（自定义事件、启动游戏前优化、百宝箱按钮均由此进入）。
        /// 非管理员时自动提权到 --memory 子进程执行。
        /// </summary>
        public static void MemoryOptimize(bool ShowHint)
        {
            ModMemoryOptimize.Optimize(ShowHint);
        }

        /// <summary>
        /// 内存优化的实际执行（供 --memory 提权子进程调用，退出码契约见 Application.xaml.cs）。
        /// </summary>
        public static void MemoryOptimizeInternal(bool ShowHint)
        {
            ModMemoryOptimize.OptimizeInternal(ShowHint);
        }

        #endregion
        public static string GetRandomCave()
        {
            return "为便于维护，开源内容中不包含百宝箱功能……";
        }
        public static string GetRandomHint()
        {
            return "为便于维护，开源内容中不包含百宝箱功能……";
        }
        public static string GetRandomPresetHint()
        {
            return "为便于维护，开源内容中不包含百宝箱功能……";
        }

    }
}

