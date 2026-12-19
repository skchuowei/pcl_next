using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Xml.Linq;
using MeloongCore;
using MeloongCore.Extensions;
using MeloongCore.Wpf.Extensions;
using Microsoft.VisualBasic;
using Microsoft.VisualBasic.CompilerServices;
using Newtonsoft.Json.Linq;

namespace PCL
{
    public partial class PageSpeedLeft
    {
        private const int WatcherInterval = 300;

        // 初始化
        private bool IsLoad = false;

        public PageSpeedLeft()
        {
            InitializeComponent();
            this.Loaded += Page_Loaded;
        }
        private void Page_Loaded(object sender, RoutedEventArgs e)
        {

            // 进入时就刷新一次显示
            Watcher();

            // 如果在页面切换动画的 “上一页消失” 部分已经完成了下载，就直接尝试返回
            TryReturnToHome();

            if (IsLoad)
                return;
            IsLoad = true;

            // 监控定时器
            var timer = new System.Windows.Threading.DispatcherTimer() { Interval = new TimeSpan(0, 0, 0, 0, WatcherInterval) };
            timer.Tick += (_, __) => Watcher();
            timer.Start();

            // 非调试模式隐藏线程数
            if (!ModBase.ModeDebug)
            {
                this.RowDefinitions[12].Height = new GridLength(0d);
                this.RowDefinitions[13].Height = new GridLength(0d);
                this.RowDefinitions[14].Height = new GridLength(0d);
                this.RowDefinitions[15].Height = new GridLength(0d);
            }

        }

        // 定时器任务
        private readonly Dictionary<string, MyCard> RightCards = new Dictionary<string, MyCard>();
        private void Watcher()
        {
            if (!(ModMain.FrmMain.PageCurrent == (FormMain.PageStackData)FormMain.PageType.TaskManager))
                return;
            try
            {

                #region 更新左边栏
                int ThreadLimit = ModNet.NetTaskThreadLimit;
                int ThreadCount = ModNet.NetTaskThreadCount;
                if (!ModLoader.LoaderTaskbar.Any())
                {
                    // 无任务
                    this.LabProgress.Text = "100 %";
                    this.LabSpeed.Text = "0 KB/s";
                    this.LabFile.Text = "0";
                    this.LabThread.Text = ThreadLimit.ToString();
                    this.LabThread.ToolTip = $"下载线程池空闲槽位（上限 {ThreadLimit}，正在使用 0）";
                    this.LabTotalThread.Text = "0";
                    UpdateCurrentFile();
                    ResetStageTimes();
                }
                else
                {
                    // 有任务，输出基本信息
                    var Tasks = ModLoader.LoaderTaskbar.Where(l => l.Show).ToList(); // 筛选掉启动 MC 的任务（#6270）
                    double RawPercent = Tasks.Any() ? Tasks.Select(l => l.Progress).Average().Clamp(0d, 1d) : 1d;
                    string PredictText = Math.Floor(RawPercent * 100d) + "." + Math.Floor((RawPercent * 100d - Math.Floor(RawPercent * 100d)) * 100d).ToString().EnsureLength('0', 2) + " %";
                    this.LabProgress.Text = RawPercent > 0.999999d ? "100 %" : PredictText;
                    this.LabSpeed.Text = StringUtils.FormatSpeed(ModNet.NetManager.Speed);
                    this.LabFile.Text = Conversions.ToString(ModNet.NetManager.FileRemain < 0 ? "0*" : global::PCL.ModNet.NetManager.FileRemain);
                    // 剩余线程只统计下载线程池的空闲槽位；总处理线程是全部任务线程的总和（见 CountTaskThreads）
                    this.LabThread.Text = Math.Max(0, ThreadLimit - ThreadCount).ToString();
                    this.LabThread.ToolTip = $"下载线程池空闲槽位（上限 {ThreadLimit}，正在使用 {ThreadCount}）";
                    this.LabTotalThread.Text = CountTaskThreads().ToString();
                    this.LabTotalThread.ToolTip = "所有任务正在运行的线程总数（含下载分片线程与加载线程）";
                    UpdateCurrentFile();
                }
            }
            #endregion

            catch (Exception ex)
            {
                Logger.Error(ex, "任务管理左栏监视出错");
            }
            if (ModMain.FrmSpeedRight is null || ModMain.FrmSpeedRight.PanMain is null)
                return;
            try
            {
                foreach (var Loader in ModLoader.LoaderTaskbar.ToList())
                    TaskRefresh(Loader);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "任务管理右栏监视出错");
            }
        }
        /// <summary>
    /// 刷新左栏的「当前文件」（2026-11-22 新增，2026-12-12 调整）。
    /// 并发数与最慢文件已移到右栏每个任务的下载阶段行上，左栏不再承载这两项。
    /// </summary>
        private void UpdateCurrentFile()
        {
            try
            {
                var Active = new List<ModNet.NetFile>();
                foreach (var File in ModNet.NetManager.AllFiles.Values)
                {
                    if (File.State == ModNet.NetState.Connecting || File.State == ModNet.NetState.Reading || File.State == ModNet.NetState.Downloading)
                        Active.Add(File);
                }
                if (Active.Count == 0)
                {
                    SetFileNameText(this.LabCurrentFile, "—", "—");
                    return;
                }
                ModNet.NetFile Fastest = Active[0];
                foreach (var File in Active)
                {
                    if (File.Speed > Fastest.Speed)
                        Fastest = File;
                }
                string FastName = Fastest.LocalName ?? "未知文件";
                SetFileNameText(this.LabCurrentFile, FastName, FastName + " · " + StringUtils.FormatSpeed(Math.Max(0L, Fastest.Speed)));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "刷新下载文件信息失败");
            }
        }

        /// <summary>
    /// 统计所有任务的线程总数（2026-12-12 新增）。
    /// 下载分片线程用引擎的全局计数（覆盖任务管理器之外的下载，如百宝箱自定义下载）；
    /// 其余加载器逐个看自己的工作线程是否还活着，并跳过下载加载器以免与全局计数重复。
    /// </summary>
        private static int CountTaskThreads()
        {
            int Total = ModNet.NetTaskThreadCount;
            foreach (var Task in ModLoader.LoaderTaskbar.ToList())
            {
                var Loaders = new List<ModLoader.LoaderBase>();
                if (GeneralUtils.IsGenericInstanceOf(Task, typeof(ModLoader.LoaderCombo<>)))
                {
                    ModLoader.LoaderCombo<object>.GetLoaderList(Task, ref Loaders, false);
                    Loaders.Add(Task); // 根加载器自身（组合加载器线程数为 0）
                }
                else
                {
                    Loaders.Add(Task);
                }
                foreach (var Loader in Loaders)
                {
                    if (Loader is null || Loader is ModNet.LoaderDownload)
                        continue;
                    Total += Loader.RunningThreadCount;
                }
            }
            return Total;
        }

        /// <summary>
    /// 取某个加载器阶段自己的下载状态（2026-12-12 新增，2026-12-13 修正）。
    /// 只有 <see cref="ModNet.LoaderDownload"/> 阶段才有文件级数据，其它阶段返回 false。
    /// 「最慢文件」只在真正传输数据的文件里挑：连接中 / 读取响应头的文件还没收到任何字节，
    /// 速度必然是 0，若把它们算进来，最慢文件会永远是一个 0 KB/s 的连接中文件（2026-12-13 修正）。
    /// </summary>
        private static bool TryGetStageDownloadInfo(ModLoader.LoaderBase Loader, out int ActiveFiles, out int ActiveThreads, out int PreparingFiles, out ModNet.NetFile Slowest)
        {
            ActiveFiles = 0;
            ActiveThreads = 0;
            PreparingFiles = 0;
            Slowest = null;
            if (Loader is not ModNet.LoaderDownload Download || Download.Files is null)
                return false;
            long SlowestSpeed = long.MaxValue;
            foreach (var File in Download.Files)
            {
                if (File is null)
                    continue;
                if (File.State != ModNet.NetState.Connecting && File.State != ModNet.NetState.Reading && File.State != ModNet.NetState.Downloading)
                    continue;
                ActiveFiles += 1;
                if (File.Threads is not null)
                {
                    foreach (var Thread in File.Threads)
                    {
                        if (!Thread.IsEnded)
                            ActiveThreads += 1;
                    }
                }
                // 每个活动文件都读一次，保持各文件自己的 200 ms 采样节奏连续，避免长期不读导致下次取速偏差
                long Speed = Math.Max(0L, File.Speed);
                if (File.State != ModNet.NetState.Downloading)
                {
                    // 还在建立连接或读响应头，没有收数据，不参与最慢比较
                    PreparingFiles += 1;
                    continue;
                }
                // 真正在收数据的文件里取最慢的；速度为 0 的卡死文件也算「最慢」，用户能看到卡在谁身上
                if (Speed < SlowestSpeed)
                {
                    SlowestSpeed = Speed;
                    Slowest = File;
                }
            }
            return true;
        }

        /// <summary>
    /// 拼出某个阶段行的悬浮提示（2026-12-12 新增，2026-12-13 改为每个阶段都有内容）。
    /// 下载阶段给出并发下载数与最慢文件，非下载阶段说明没有文件级数据，末尾统一附上状态，
    /// 这样鼠标停在任意阶段都能看到信息，不会出现「没内容所以不显示」。
    /// </summary>
        private static string BuildStageToolTip(ModLoader.LoaderBase Loader, bool IsDownloadStage, int ActiveFiles, int ActiveThreads, int PreparingFiles, ModNet.NetFile Slowest)
        {
            var Lines = new List<string>();
            if (IsDownloadStage)
            {
                Lines.Add("并发下载：" + ActiveFiles + " 个文件" + (ActiveThreads > 0 ? $"（{ActiveThreads} 个线程）" : ""));
                if (Slowest is not null)
                {
                    Lines.Add("最慢文件：" + (Slowest.LocalName ?? "未知文件"));
                    Lines.Add("速度：" + StringUtils.FormatSpeed(Math.Max(0L, Slowest.Speed)));
                }
                else if (ActiveFiles > 0)
                {
                    // 有活动文件但都还在连接 / 读响应头，还没有字节流入，速度即 0，直接说明原因而不是报 0 KB/s
                    Lines.Add("最慢文件：暂无（文件都在建立连接或读取响应头，还没有数据流入）");
                }
                else
                {
                    Lines.Add("该阶段当前没有正在下载的文件");
                }
                if (Slowest is not null && PreparingFiles > 0)
                    Lines.Add("另有 " + PreparingFiles + " 个文件正在连接 / 准备分片");
            }
            else
            {
                Lines.Add("该阶段不是文件下载阶段，没有文件级数据");
            }
            Lines.Add("状态：" + GetStateText(Loader.State));
            return string.Join("\n", Lines);
        }

        /// <summary>
    /// 加载器状态的中文说明（2026-12-13 新增），用于悬浮提示。
    /// </summary>
        private static string GetStateText(ModBase.LoadState State)
        {
            switch (State)
            {
                case ModBase.LoadState.Waiting:
                    return "等待中";
                case ModBase.LoadState.Loading:
                    return "执行中";
                case ModBase.LoadState.Finished:
                    return "已完成";
                case ModBase.LoadState.Canceled:
                    return "已中断";
                case ModBase.LoadState.Failed:
                    return "失败";
                default:
                    return State.ToString();
            }
        }

        /// <summary>
    /// 给控件挂一个常驻 ToolTip，并返回里面的文本块（2026-12-13 新增）。
    /// 以前每次刷新都整体替换 ToolTip 字符串，提示正显示时被替换会立刻关掉，表现为「有时显示有时不显示」；
    /// 改成复用同一个 ToolTip、只改内部文本，就能一边显示一边更新。
    /// </summary>
        private static void EnsureToolTip(FrameworkElement Target, out TextBlock Content)
        {
            if (Target.ToolTip is ToolTip Tip && Tip.Content is TextBlock Block)
            {
                Content = Block;
                return;
            }
            Content = new TextBlock() { TextWrapping = TextWrapping.Wrap, MaxWidth = 460d };
            Target.ToolTip = new ToolTip() { Content = Content };
            // 默认 5 秒会自动收起，鼠标不动也会消失；任务信息需要长时间停留，这里放宽到 1 分钟
            ToolTipService.SetShowDuration(Target, 60000);
        }

        private static void SetFileNameText(System.Windows.Controls.TextBlock Target, string Text, string ToolTip)
        {
            if (Target.Text != Text)
                Target.Text = Text;
            if ((Target.ToolTip as string) != ToolTip)
                Target.ToolTip = ToolTip;
        }

        /// <summary>
    /// 记录各加载器阶段的起止时刻（2026-11-22 新增）。
    /// 只在 UI 侧按 300 ms 轮询观测，不侵入加载器与下载器核心状态机。
    /// </summary>
        private readonly object StageTimeLock = new object();
        private readonly Dictionary<ModLoader.LoaderBase, long> StageStartTimes = new Dictionary<ModLoader.LoaderBase, long>();
        private readonly Dictionary<ModLoader.LoaderBase, long> StageEndTimes = new Dictionary<ModLoader.LoaderBase, long>();

        private void TrackStageTime(ModLoader.LoaderBase Loader)
        {
            long Now = ModBase.GetTimeMs();
            lock (StageTimeLock)
            {
                if (Loader.State == ModBase.LoadState.Loading)
                {
                    if (!StageStartTimes.ContainsKey(Loader))
                    {
                        StageStartTimes[Loader] = Now;
                        StageEndTimes.Remove(Loader);
                    }
                }
                else if (Loader.State >= ModBase.LoadState.Finished && StageStartTimes.ContainsKey(Loader) && !StageEndTimes.ContainsKey(Loader))
                {
                    StageEndTimes[Loader] = Now;
                }
            }
        }

        private void ResetStageTimes()
        {
            lock (StageTimeLock)
            {
                if (StageStartTimes.Count == 0 && StageEndTimes.Count == 0)
                    return;
                StageStartTimes.Clear();
                StageEndTimes.Clear();
            }
        }

        /// <summary>
    /// 把加载器耗时格式化为卡片行尾的附注（未观测到开始时刻时返回空串）。
    /// </summary>
        private string FormatElapsedLabel(ModLoader.LoaderBase Loader)
        {
            long Start = 0L;
            long Stop = 0L;
            lock (StageTimeLock)
            {
                if (!StageStartTimes.TryGetValue(Loader, out Start))
                    return "";
                StageEndTimes.TryGetValue(Loader, out Stop);
            }
            long Now = ModBase.GetTimeMs();
            long Ms = Math.Max(0L, (Stop > 0L && Stop >= Start ? Stop : Now) - Start);
            if (Ms <= 0L)
                return "";
            string Time;
            if (Ms < 10000L)
                Time = (Ms / 1000d).ToString("0.0") + " s";
            else if (Ms < 60000L)
                Time = Ms / 1000L + " s";
            else
                Time = Ms / 60000L + ":" + (Ms % 60000L / 1000L).ToString("00");
            return "  ·  " + Time;
        }

        /// <summary>
    /// 刷新一张任务卡片里所有下载阶段行的文字、悬浮提示，以及卡片标题上的并发数（2026-12-12 新增）。
    /// 每个阶段各自统计自己的并发文件数、线程数与最慢文件，互不干扰；没有文件级数据的阶段只保留名称与耗时。
    /// </summary>
        private void RefreshStageRows(MyCard Card, Grid RowGrid, ModLoader.LoaderBase Loader, List<ModLoader.LoaderBase> LoaderList)
        {
            try
            {
                int TotalFiles = 0;
                int TotalThreads = 0;
                for (int Row = 0; Row < LoaderList.Count; Row++)
                {
                    ModLoader.LoaderBase SubTask = LoaderList[Row];
                    int Index = Row * 2 + 1;
                    string Text = (SubTask.Name ?? "") + FormatElapsedLabel(SubTask);
                    bool IsDownloadStage = TryGetStageDownloadInfo(SubTask, out int StageFiles, out int StageThreads, out int StagePreparing, out ModNet.NetFile Slowest);
                    if (IsDownloadStage)
                    {
                        TotalFiles += StageFiles;
                        TotalThreads += StageThreads;
                        if (StageFiles > 0)
                            Text += "  ·  并发 " + StageFiles;
                    }
                    // 每个阶段都有一份提示，下载阶段给最慢文件，其它阶段说明没有文件级数据
                    string ToolTip = BuildStageToolTip(SubTask, IsDownloadStage, StageFiles, StageThreads, StagePreparing, Slowest);
                    if (RowGrid.Children.Count > Index && RowGrid.Children[Index] is TextBlock Label)
                    {
                        if (Label.Text != Text)
                            Label.Text = Text;
                        EnsureToolTip(Label, out TextBlock LabelTip);
                        if (LabelTip.Text != ToolTip)
                            LabelTip.Text = ToolTip;
                    }
                    // 行首的状态图标也挂同一份提示，鼠标落在图标上同样能看到；图标会随状态重建，因此每次都补挂
                    if (Index > 0 && RowGrid.Children.Count > Index - 1 && RowGrid.Children[Index - 1] is FrameworkElement Icon)
                    {
                        EnsureToolTip(Icon, out TextBlock IconTip);
                        if (IconTip.Text != ToolTip)
                            IconTip.Text = ToolTip;
                    }
                }
                string Title = (Loader.Name ?? "") + (TotalFiles > 0 ? $"  ·  并发 {TotalFiles}" + (TotalThreads > TotalFiles ? $" / {TotalThreads} 线程" : "") : "");
                if (Card.Title != Title)
                    Card.Title = Title;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, $"刷新下载阶段信息失败（{Loader.Name}）");
            }
        }

        public void TaskRefresh(ModLoader.LoaderBase Loader)
        {
            if (Loader is null || !Loader.Show)
                return;
            try
            {
                // 获取实际加载器列表。VB 原文是 CType(Loader, Object).GetLoaderList() 的晚绑定调用
                // （只有 LoaderCombo 才有这个方法）；迁移器把它写成了 ((dynamic)(List<LoaderBase>)((object)Loader))
                // .GetLoaderList()，多插的强转在 LoaderCombo 上必然抛 InvalidCastException，
                // 导致任务管理页整页空白并弹出错误框（2026-11-11 修复）。
                List<ModLoader.LoaderBase> LoaderList;
                if (GeneralUtils.IsGenericInstanceOf(Loader, typeof(ModLoader.LoaderCombo<>)))
                {
                    LoaderList = ((dynamic)Loader).GetLoaderList(true);
                }
                else
                {
                    // 非 LoaderCombo（如 LoaderTask）没有子加载器，卡片就显示自己。
                    LoaderList = new List<ModLoader.LoaderBase> { Loader };
                }
                foreach (var SubTask in LoaderList)
                    TrackStageTime(SubTask);
                if (RightCards.ContainsKey(Loader.Name))
                {
                    // 已有此卡片
                    Grid Card = RightCards[Loader.Name];
                    MyCard CardControl = (MyCard)Card;
                    double NewValue = Loader.Progress + (double)Loader.State;
                    if (ModBase.Val(Card.Tag) == NewValue)
                    {
                        // 进度没变时早期返回会漏掉并发数、最慢文件与耗时的刷新（例如任务卡住但线程仍在跑），
                        // 这里先补一次行刷新再返回（2026-12-12 修正）。
                        if ((Loader.State == ModBase.LoadState.Loading || Loader.State == ModBase.LoadState.Waiting) && Card.Children.Count > 3 && Card.Children[3] is Grid SameRowGrid)
                            RefreshStageRows(CardControl, SameRowGrid, Loader, LoaderList);
                        return;
                    }
                    Card.Tag = NewValue;
                    if (Card.Children.Count <= 3)
                    {
                        Logger.Warn($"元素不足的卡片：{Loader.Name}");
                        return;
                    }
                    Card = (Grid)Card.Children[3];
                    try
                    {
                        switch (Loader.State)
                        {
                            case ModBase.LoadState.Failed:
                                {
                                    #region 失败，更新卡片
                                    Card.RowDefinitions.Clear();
                                    Card.Children.Clear();
                                    Card.Children.Add((UIElement)ModBase.GetObjectFromXML("<Path xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" Stretch=\"Uniform\" Tag=\"Failed\" Data=\"F1 M2.5,0 L0,2.5 7.5,10 0,17.5 2.5,20 10,12.5 17.5,20 20,17.5 12.5,10 20,2.5 17.5,0 10,7.5 2.5,0Z\" Height=\"15\" Width=\"15\" HorizontalAlignment=\"Center\" Grid.Column=\"0\" Grid.Row=\"0\" Fill=\"{DynamicResource ColorBrush3}\" Margin=\"0,1,0,0\" VerticalAlignment=\"Top\"/>"));
                                    TextBlock Tb = (TextBlock)ModBase.GetObjectFromXML("<TextBlock xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" TextWrapping=\"Wrap\" HorizontalAlignment=\"Left\" ToolTip=\"单击复制错误详情\" Grid.Column=\"1\" Grid.Row=\"0\" Margin=\"0,0,0,5\" />");
                                    Tb.Text = Loader.Error.GetDisplay(true);
                                    Tb.MouseLeftButtonDown += (sender, e) =>
                {
                    ModBase.ClipboardSet(((dynamic)sender).Text, false);
                    ModMain.Hint("已复制错误详情！", ModMain.HintType.Green);
                };
                                    Card.Children.Add(Tb);
                                    break;
                                }
                            #endregion
                            case ModBase.LoadState.Finished:
                            case ModBase.LoadState.Canceled:
                                {
                                    #region 完成或中断，销毁卡片并返回
                                    ModAnimation.AniDispose((MyCard)Card.Parent, true, (_) => TryReturnToHome());
                                    break;
                                }
                            #endregion
                            case ModBase.LoadState.Loading:
                            case ModBase.LoadState.Waiting:
                                {
                                    #region 进度不同，更新卡片
                                    do
                                    {
                                        try
                                        {
                                            if (Card.Children.Count < LoaderList.Count * 2)
                                            {
                                                Logger.Warn($"刷新任务管理卡片 {Loader.Name} 失败：卡片中仅有 {Card.Children.Count} 个子项，要求至少有 {LoaderList.Count * 2} 个子项");
                                                break;
                                            }
                                            int Row = 0;
                                            foreach (var SubTask in LoaderList)
                                            {
                                                switch (SubTask.State)
                                                {
                                                    case ModBase.LoadState.Waiting:
                                                        {
                                                            if (Conversions.ToBoolean(Operators.ConditionalCompareObjectNotEqual(((FrameworkElement)Card.Children[Row * 2]).Tag, "Waiting", false)))
                                                            {
                                                                Card.Children.RemoveAt(Row * 2);
                                                                Card.Children.Insert(Row * 2, (UIElement)ModBase.GetObjectFromXML("<Path xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:local=\"clr-namespace:PCL;assembly=pcl-next\" Stretch=\"Uniform\" Tag=\"Waiting\" Data=\"F1 M5,0 a5,5 360 1 0 0,0.0001 m15,0 a5,5 360 1 0 0,0.0001 m15,0 a5,5 360 1 0 0,0.0001 Z\" Width=\"18\" HorizontalAlignment=\"Center\" Grid.Column=\"0\" Grid.Row=\"" + Row + "\" Fill=\"{DynamicResource ColorBrush3}\" Margin=\"0,7,0,0\" VerticalAlignment=\"Top\" Height=\"6\"/>"));
                                                            }

                                                            break;
                                                        }
                                                    case ModBase.LoadState.Loading:
                                                        {
                                                            if (Conversions.ToBoolean(Operators.ConditionalCompareObjectNotEqual(((FrameworkElement)Card.Children[Row * 2]).Tag, "Loading", false)))
                                                            {
                                                                Card.Children.RemoveAt(Row * 2);
                                                                Card.Children.Insert(Row * 2, (UIElement)ModBase.GetObjectFromXML("<TextBlock xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:local=\"clr-namespace:PCL;assembly=pcl-next\" Text=\"" + Math.Floor(SubTask.Progress * 100d) + "%\" Tag=\"Loading\" HorizontalAlignment=\"Center\" Grid.Column=\"0\" Grid.Row=\"" + Row + "\" Foreground=\"{DynamicResource ColorBrush3}\"/>"));
                                                            }
                                                            else
                                                            {
                                                                ((TextBlock)Card.Children[Row * 2]).Text = Math.Floor(SubTask.Progress * 100d) + "%";
                                                            }
                                                            break;
                                                        }
                                                    case ModBase.LoadState.Finished:
                                                        {
                                                            if (Conversions.ToBoolean(Operators.ConditionalCompareObjectNotEqual(((FrameworkElement)Card.Children[Row * 2]).Tag, "Finished", false)))
                                                            {
                                                                Card.Children.RemoveAt(Row * 2);
                                                                Card.Children.Insert(Row * 2, (UIElement)ModBase.GetObjectFromXML("<Path xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\" xmlns:x=\"http://schemas.microsoft.com/winfx/2006/xaml\" xmlns:local=\"clr-namespace:PCL;assembly=pcl-next\" Stretch=\"Uniform\" Tag=\"Finished\" Data=\"F1 M 23.7501,33.25L 34.8334,44.3333L 52.2499,22.1668L 56.9999,26.9168L 34.8334,53.8333L 19.0001,38L 23.7501,33.25 Z\" Height=\"16\" Width=\"15\" HorizontalAlignment=\"Center\" Grid.Column=\"0\" Grid.Row=\"" + Row + "\" Fill=\"{DynamicResource ColorBrush3}\" Margin=\"0,3,0,0\" VerticalAlignment=\"Top\"/>"));
                                                            }
                                                            break;
                                                        }
                                                }
                                                Row += 1;
                                            }
                                            // 统一刷新各行文字、并发数与悬浮提示（2026-12-12 新增）
                                            RefreshStageRows(CardControl, Card, Loader, LoaderList);
                                        }
                                        catch (Exception ex)
                                        {
                                            Logger.Error(ex, $"刷新任务管理卡片 {Loader.Name} 失败");
                                        }
                                    }
                                    while (false);
                                    break;
                                }
                                #endregion
                        }
                    }
                    catch (Exception ex)
                    {
                        Logger.Error(ex, $"更新任务管理显示失败（{Loader.State}）");
                    }
                }
                else if (!(Loader.State == ModBase.LoadState.Canceled || Loader.State == ModBase.LoadState.Finished))
                {
                    try
                    {
                        #region 没有卡片且未中断或完成，添加新的卡片
                        string CardXAML = @"
                        <local:MyCard xmlns=""http://schemas.microsoft.com/winfx/2006/xaml/presentation"" xmlns:x=""http://schemas.microsoft.com/winfx/2006/xaml"" xmlns:local=""clr-namespace:PCL;assembly=pcl-next""
                            Tag=""" + (Loader.Progress + (double)Loader.State) + "\" Title=\"" + StringUtils.XmlEscape(Loader.Name) + @""" Margin=""0,0,0,15"">
                            <Grid Margin=""14,40,15,10"">
                                <Grid.ColumnDefinitions>
                                    <ColumnDefinition Width=""50""/>
                                    <ColumnDefinition/>
                                </Grid.ColumnDefinitions>
                                <Grid.RowDefinitions>";
                        foreach (var SubTask in LoaderList)
                            CardXAML += "<RowDefinition Height=\"26\"/>";
                        CardXAML += "</Grid.RowDefinitions>";
                        int Row = 0;
                        foreach (var SubTask in LoaderList)
                        {
                            switch (SubTask.State)
                            {
                                case ModBase.LoadState.Waiting:
                                    {
                                        CardXAML += "<Path Stretch=\"Uniform\" Tag=\"Waiting\" Data=\"F1 M5,0 a5,5 360 1 0 0,0.0001 m15,0 a5,5 360 1 0 0,0.0001 m15,0 a5,5 360 1 0 0,0.0001 Z\" Width=\"18\" HorizontalAlignment=\"Center\" Grid.Column=\"0\" Grid.Row=\"" + Row + "\" Fill=\"{DynamicResource ColorBrush3}\" Margin=\"0,7,0,0\" VerticalAlignment=\"Top\" Height=\"6\"/>";
                                        break;
                                    }
                                case ModBase.LoadState.Loading:
                                    {
                                        CardXAML += "<TextBlock Text=\"" + Math.Floor(SubTask.Progress * 100d) + "%\" Tag=\"Loading\" HorizontalAlignment=\"Center\" Grid.Column=\"0\" Grid.Row=\"" + Row + "\" Foreground=\"{DynamicResource ColorBrush3}\" />";
                                        break;
                                    }
                                case ModBase.LoadState.Finished:
                                    {
                                        CardXAML += "<Path Stretch=\"Uniform\" Tag=\"Finished\" Data=\"F1 M 23.7501,33.25L 34.8334,44.3333L 52.2499,22.1668L 56.9999,26.9168L 34.8334,53.8333L 19.0001,38L 23.7501,33.25 Z\" Height=\"16\" Width=\"15\" HorizontalAlignment=\"Center\" Grid.Column=\"0\" Grid.Row=\"" + Row + "\" Fill=\"{DynamicResource ColorBrush3}\" Margin=\"0,3,0,0\" VerticalAlignment=\"Top\"/>";
                                        break;
                                    }

                                default:
                                    {
                                        CardXAML += "<Path Stretch=\"Uniform\" Tag=\"Failed\" Data=\"F1 M2.5,0 L0,2.5 7.5,10 0,17.5 2.5,20 10,12.5 17.5,20 20,17.5 12.5,10 20,2.5 17.5,0 10,7.5 2.5,0Z\" Height=\"15\" Width=\"15\" HorizontalAlignment=\"Center\" Grid.Column=\"0\" Grid.Row=\"" + Row + "\" Fill=\"{DynamicResource ColorBrush3}\" Margin=\"0,1,0,0\" VerticalAlignment=\"Top\"/>";
                                        break;
                                    }
                            }
                            // Background="Transparent" 让整行宽度都可命中鼠标，否则只有文字笔画上能触发悬浮提示（2026-12-13）
                            CardXAML += "<TextBlock Text=\"" + StringUtils.XmlEscape(SubTask.Name) + FormatElapsedLabel(SubTask).Replace("\"", "") + "\" HorizontalAlignment=\"Stretch\" Background=\"Transparent\" Grid.Column=\"1\" Grid.Row=\"" + Row + "\"/>";
                            Row += 1;
                        }
                        CardXAML += "</Grid></local:MyCard>";
                        // 实例化控件
                        MyCard Card;
                        try
                        {
                            Card = (MyCard)ModBase.GetObjectFromXML(CardXAML);
                        }
                        catch (Exception ex)
                        {
                            Logger.Warn(ex, "新建任务管理卡片失败");
                            Logger.Info($"出错的卡片内容：{Constants.vbCrLf}{CardXAML}");
                            throw;
                        }
                        ModMain.FrmSpeedRight.PanMain.Children.Insert(0, Card);
                        RightCards.Add(Loader.Name, Card);
                        Logger.Info($"新建任务管理卡片：{Loader.Name}");
                        // 建卡时就按当前状态填一次各行文字、并发数与悬浮提示（2026-12-12 新增）
                        if (Card.Children.Count > 3 && Card.Children[3] is Grid NewRowGrid)
                            RefreshStageRows(Card, NewRowGrid, Loader, LoaderList);
                        // 添加取消按钮
                        var Cancel = new MyIconButton() { Name = "BtnCancel", Logo = "F1 M2,0 L0,2 8,10 0,18 2,20 10,12 18,20 20,18 12,10 20,2 18,0 10,8 2,0Z", Height = 20d, Margin = new Thickness(0d, 10d, 10d, 0d), LogoScale = 1.1d, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top };
                        Card.Children.Add(Cancel);
                        Cancel.Click += (sender, e) =>
        {
            ModAnimation.AniDispose((dynamic)(sender), false);
            ModAnimation.AniDispose(Card, true, (_) => { if (ModMain.FrmSpeedRight.PanMain.Children.Count == 0 && ModMain.FrmMain.PageCurrent == (FormMain.PageStackData)FormMain.PageType.TaskManager) ModMain.FrmMain.PageBack(); });
            RightCards.Remove(Loader.Name);
            ModLoader.LoaderTaskbar.Remove(Loader);
            Logger.Info($"关闭任务管理卡片：{Loader.Name}，且移出任务列表");
            ModBase.RunInThread(() => Loader.Cancel());
        };
                        // 如果已经失败，再刷新一次，修改成失败的控件
                        if (Loader.State == ModBase.LoadState.Failed)
                        {
                            Card.Tag = null; // 避免重复导致刷新无效
                            TaskRefresh(Loader);
                        }
                    }
                    #endregion
                    catch (Exception ex)
                    {
                        Logger.Error(ex, "添加任务管理卡片失败");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "刷新任务管理显示失败");
            }
        }
        public void TaskRemove(object Loader)
        {
            if (RightCards.ContainsKey(Conversions.ToString(((dynamic)Loader).Name)))
            {
                ModBase.RunInUiWait(() =>
        {
            // 移除已有的卡片
            Grid Card = RightCards[Conversions.ToString(((dynamic)Loader).Name)];
            ModMain.FrmSpeedRight.PanMain.Children.Remove(Card);
            RightCards.Remove(Conversions.ToString(((dynamic)Loader).Name));
            Logger.Info($"移除任务管理卡片：{Conversions.ToString((object)((dynamic)Loader).Name)}");
        });
            }
        }

        /// <summary>
    /// 若没有任务，尝试返回主页。
    /// </summary>
        private void TryReturnToHome()
        {
            if (ModMain.FrmSpeedRight.PanMain.Children.Count == 0 && ModMain.FrmMain.PageCurrent == (FormMain.PageStackData)FormMain.PageType.TaskManager)
            {
                ModMain.FrmMain.PageBack();
            }
        }

    }
}