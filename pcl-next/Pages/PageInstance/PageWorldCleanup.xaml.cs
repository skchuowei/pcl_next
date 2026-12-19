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

namespace PCL
{
    /// <summary>存档详情 → 物品与实体清理：扫描实体类型，勾选后离线清理。</summary>
    public partial class PageWorldCleanup
    {
        private bool CleanupRunning;
        private WorldEntityScanResult LastScan;

        public PageWorldCleanup()
        {
            InitializeComponent();
            this.Loaded += (_, __) => RefreshWorld();
        }

        private static WorldSummary CurrentWorld => PageWorldLeft.World;

        /// <summary>刷新页头并复位扫描结果；清理进行中时只更新页头。</summary>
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

            if (CleanupRunning)
                return;
            LastScan = null;
            this.PanEntityTypes.Children.Clear();
            this.LabEntitySummary.Text = "点击「扫描存档」查看当前存档中的实体类型与数量。";
            this.LabCleanupStatus.Text = "";
            this.TextCleanupReport.Text = "";
            this.TextCleanupReport.Visibility = Visibility.Collapsed;
            this.BarCleanup.Value = 0;
        }

        private bool TryGetWorld(out WorldSummary world)
        {
            world = CurrentWorld;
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
            return true;
        }

        private static List<string> SortEntityIds(WorldEntityScanResult result)
        {
            int Priority(string id) => id switch
            {
                "minecraft:item" => 0,
                "minecraft:experience_orb" => 1,
                _ => 2
            };
            return result.Counts.Keys
                .OrderBy(Priority)
                .ThenByDescending(id => result.Counts[id])
                .ThenBy(id => id, StringComparer.Ordinal)
                .ToList();
        }

        private void RenderEntityTypes(WorldEntityScanResult result)
        {
            LastScan = result;
            this.PanEntityTypes.Children.Clear();
            if (result.Total == 0)
            {
                this.LabEntitySummary.Text = result.Warnings.Count > 0
                    ? "没有检测到可清理的实体。"
                    : "没有检测到实体。";
                return;
            }
            this.LabEntitySummary.Text = $"共检测到 {result.Total} 个实体，{result.Counts.Count} 种类型（分布在 {result.EntityChunks} 个区块）。勾选要清理的类型后点击「清理所选」。";
            foreach (var id in SortEntityIds(result))
            {
                var count = result.Counts[id];
                var box = new MyCheckBox
                {
                    Text = $"{WorldEntityCleanup.GetFriendlyName(id)}（{id}）· {count}",
                    Tag = id,
                    Margin = new Thickness(0, 0, 24, 8),
                    Checked = id is "minecraft:item" or "minecraft:experience_orb"
                };
                this.PanEntityTypes.Children.Add(box);
            }
        }

        private static string BuildScanReport(WorldEntityScanResult result)
        {
            var lines = new List<string>
            {
                $"共 {result.Total} 个实体，{result.Counts.Count} 种类型，分布在 {result.EntityChunks} 个区块。"
            };
            if (result.Total == 0)
            {
                lines.Add("这个存档里没有检测到实体。");
            }
            else
            {
                lines.Add("");
                lines.Add("各类型数量：");
                foreach (var id in SortEntityIds(result).Take(40))
                    lines.Add($"　{WorldEntityCleanup.GetFriendlyName(id)}（{id}）：{result.Counts[id]}");
                if (result.Counts.Count > 40)
                    lines.Add($"　……另有 {result.Counts.Count - 40} 种类型未列出。");
            }
            if (result.Warnings.Count > 0)
            {
                lines.Add("");
                lines.Add("提示：");
                foreach (var warning in result.Warnings.Take(8))
                    lines.Add("　" + warning);
            }
            return string.Join(Environment.NewLine, lines);
        }

        private async Task<WorldEntityScanResult> RunScanAsync(bool showReport)
        {
            if (!TryGetWorld(out var world))
                return null;
            SetBusy(true);
            this.LabCleanupStatus.Text = "正在扫描存档中的实体……";
            this.BarCleanup.Value = 0;
            try
            {
                var progress = new Progress<WorldCleanupProgress>(p =>
                {
                    this.LabCleanupStatus.Text = $"{p.Stage}…… {p.Percent:0}%";
                    this.BarCleanup.Value = p.Percent;
                });
                var result = await Task.Run(() => WorldEntityCleanup.Scan(world.Directory, CancellationToken.None, progress));
                RenderEntityTypes(result);
                if (showReport)
                {
                    this.TextCleanupReport.Text = BuildScanReport(result);
                    this.TextCleanupReport.Visibility = Visibility.Visible;
                    this.LabCleanupStatus.Text = result.Total > 0
                        ? $"扫描完成：共 {result.Total} 个实体，{result.Counts.Count} 种类型。勾选后点击「清理所选」。"
                        : "扫描完成：没有检测到可清理的实体。";
                }
                return result;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "扫描存档实体失败");
                this.LabCleanupStatus.Text = "扫描失败：" + ex.Message;
                ModMain.Hint("扫描存档实体失败：" + ex.Message, ModMain.HintType.Red);
                return null;
            }
            finally
            {
                SetBusy(false);
            }
        }

        private async void BtnScanEntities_Click(object sender, MouseButtonEventArgs e)
        {
            if (CleanupRunning)
                return;
            this.TextCleanupReport.Visibility = Visibility.Collapsed;
            await RunScanAsync(showReport: true);
        }

        private void BtnSelectItems_Click(object sender, MouseButtonEventArgs e)
        {
            if (CleanupRunning)
                return;
            foreach (var box in this.PanEntityTypes.Children.OfType<MyCheckBox>())
            {
                var id = box.Tag as string;
                box.Checked = id is "minecraft:item" or "minecraft:experience_orb";
            }
        }

        private void BtnSelectNone_Click(object sender, MouseButtonEventArgs e)
        {
            if (CleanupRunning)
                return;
            foreach (var box in this.PanEntityTypes.Children.OfType<MyCheckBox>())
                box.Checked = false;
        }

        private async void BtnCleanEntities_Click(object sender, MouseButtonEventArgs e)
        {
            if (CleanupRunning)
                return;
            if (!TryGetWorld(out var world))
                return;
            if (LastScan is null)
            {
                ModMain.Hint("请先点击「扫描存档」查看实体类型。", ModMain.HintType.Blue);
                return;
            }

            var selected = new List<string>();
            var total = 0;
            foreach (var box in this.PanEntityTypes.Children.OfType<MyCheckBox>())
            {
                if (!box.Checked) continue;
                if (box.Tag is not string id) continue;
                selected.Add(id);
                if (LastScan.Counts.TryGetValue(id, out var count))
                    total += count;
            }
            if (selected.Count == 0)
            {
                ModMain.Hint("请至少勾选一种要清理的实体类型。", ModMain.HintType.Red);
                return;
            }

            var topLines = selected
                .OrderByDescending(id => LastScan.Counts.TryGetValue(id, out var c) ? c : 0)
                .Take(8)
                .Select(id => $"　{WorldEntityCleanup.GetFriendlyName(id)}（{id}）：{(LastScan.Counts.TryGetValue(id, out var c) ? c : 0)} 个")
                .ToList();
            var extra = selected.Count > 8 ? $"{Environment.NewLine}　……另有 {selected.Count - 8} 种类型" : "";
            var message = $"将清理这个存档中的 {total} 个实体（{selected.Count} 种类型）：{Environment.NewLine}" +
                          string.Join(Environment.NewLine, topLines) + extra + Environment.NewLine + Environment.NewLine +
                          (ChkCleanupKeepNamed.Checked ? "带自定义名称的实体会被保留。" + Environment.NewLine : "") +
                          (ChkCleanupBackup.Checked ? "清理前会自动创建一份存档备份。" + Environment.NewLine : "") +
                          "清理会直接修改当前存档且无法撤销，请确认游戏已完全退出。是否继续？";
            if (ModMain.MyMsgBox(message, "清理物品与实体", "开始清理", "取消") != 1)
                return;

            var keepNamed = this.ChkCleanupKeepNamed.Checked;
            var autoBackup = this.ChkCleanupBackup.Checked;
            var backupDir = PageWorldLeft.BackupDirectory;
            if (autoBackup && string.IsNullOrWhiteSpace(backupDir))
            {
                ModMain.Hint("当前实例信息无效，无法确定备份目录。", ModMain.HintType.Red);
                return;
            }

            SetBusy(true);
            this.LabCleanupStatus.Text = "正在准备清理……";
            this.BarCleanup.Value = 0;
            try
            {
                WorldBackupInfo backup = null;
                if (autoBackup)
                {
                    var backupProgress = new Progress<WorldBackupProgress>(p =>
                    {
                        this.LabCleanupStatus.Text = $"备份：{p.Stage}…… {p.Percent:0}%";
                        this.BarCleanup.Value = p.Percent;
                    });
                    backup = await Task.Run(() => WorldBackupService.CreateBackup(world.Directory, backupDir, false, CancellationToken.None, backupProgress));
                }

                var cleanupProgress = new Progress<WorldCleanupProgress>(p =>
                {
                    this.LabCleanupStatus.Text = $"{p.Stage}…… {p.Percent:0}%";
                    this.BarCleanup.Value = p.Percent;
                });
                var selectedSnapshot = selected.ToList();
                var report = await Task.Run(() => WorldEntityCleanup.Clean(world.Directory, selectedSnapshot, keepNamed, CancellationToken.None, cleanupProgress));

                var reportLines = new List<string>
                {
                    $"清理完成：共清理 {report.RemovedTotal} 个实体，修改 {report.ModifiedChunks} 个区块。"
                };
                if (backup is not null)
                    reportLines.Add("清理前备份：" + backup.FileName);
                if (report.KeptNamed > 0)
                    reportLines.Add($"按设置保留了 {report.KeptNamed} 个带自定义名称的实体。");
                if (report.Removed.Count > 0)
                {
                    reportLines.Add("");
                    reportLines.Add("已清理类型：");
                    foreach (var pair in report.Removed.OrderByDescending(p => p.Value))
                        reportLines.Add($"　{WorldEntityCleanup.GetFriendlyName(pair.Key)}（{pair.Key}）：{pair.Value}");
                }
                if (report.Warnings.Count > 0)
                {
                    reportLines.Add("");
                    reportLines.Add("提示：");
                    foreach (var warning in report.Warnings.Take(8))
                        reportLines.Add("　" + warning);
                }
                this.TextCleanupReport.Text = string.Join(Environment.NewLine, reportLines);
                this.TextCleanupReport.Visibility = Visibility.Visible;
                this.TextCleanupReport.ScrollToHome();

                // 更新存档摘要与列表，再悄悄重扫一次更新剩余实体数量
                try
                {
                    var refreshed = WorldCatalog.Read(world.Directory);
                    if (refreshed is not null)
                        PageWorldLeft.World = refreshed;
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "清理后刷新存档摘要失败");
                }
                ModMain.FrmInstanceWorld?.RefreshAll();

                try
                {
                    var after = await Task.Run(() => WorldEntityCleanup.Scan(world.Directory));
                    RenderEntityTypes(after);
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "清理后重新扫描实体失败");
                }

                this.LabCleanupStatus.Text = report.RemovedTotal > 0
                    ? $"清理完成：共清理 {report.RemovedTotal} 个实体。"
                    : "没有清理任何实体（所选实体可能都带自定义名称而被保留）。";
                if (report.RemovedTotal > 0)
                    ModMain.Hint($"已清理 {report.RemovedTotal} 个实体。", ModMain.HintType.Green);
                else
                    ModMain.Hint("没有清理任何实体。", ModMain.HintType.Blue);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "清理存档实体失败");
                this.LabCleanupStatus.Text = "清理失败：" + ex.Message;
                ModMain.Hint("清理存档实体失败：" + ex.Message, ModMain.HintType.Red);
            }
            finally
            {
                SetBusy(false);
            }
        }

        private void SetBusy(bool busy)
        {
            CleanupRunning = busy;
            this.BtnScanEntities.IsEnabled = !busy;
            this.BtnCleanEntities.IsEnabled = !busy;
            this.BtnSelectItems.IsEnabled = !busy;
            this.BtnSelectNone.IsEnabled = !busy;
            this.ChkCleanupKeepNamed.IsEnabled = !busy;
            this.ChkCleanupBackup.IsEnabled = !busy;
            this.PanEntityTypes.IsEnabled = !busy;
            this.BarCleanup.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (!busy)
                this.BarCleanup.Value = 0;
        }
    }
}