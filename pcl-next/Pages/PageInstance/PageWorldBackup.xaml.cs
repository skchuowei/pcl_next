using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using MeloongCore;
using MeloongCore.Extensions;
using PCL.Download.Worlds;

namespace PCL
{
    /// <summary>存档详情 → 备份还原：为当前存档创建 / 还原 / 删除 zip 备份。</summary>
    public partial class PageWorldBackup
    {
        private bool BackupRunning;

        public PageWorldBackup()
        {
            InitializeComponent();
            this.Loaded += (_, __) => RefreshWorld();
        }

        private static WorldSummary CurrentWorld => PageWorldLeft.World;

        /// <summary>刷新页头信息与备份列表；有任务进行中时只更新页头。</summary>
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
                this.LabBackupDir.Text = "备份目录：—";
                this.PanBackupList.Children.Clear();
                this.LabBackupEmpty.Visibility = Visibility.Visible;
                return;
            }

            this.LabWorldName.Text = "存档：" + world.DisplayName;
            var parts = new List<string> { world.Directory };
            if (!string.IsNullOrWhiteSpace(world.VersionName))
                parts.Add("版本 " + world.VersionName);
            if (world.SizeBytes > 0)
                parts.Add(StringUtils.FormatByteSize(world.SizeBytes));
            this.LabWorldInfo.Text = string.Join(" · ", parts);
            var backupDir = PageWorldLeft.BackupDirectory;
            this.LabBackupDir.Text = string.IsNullOrWhiteSpace(backupDir) ? "备份目录：—" : "备份目录：" + backupDir;

            if (BackupRunning)
                return;
            RefreshList();
        }

        private void RefreshList()
        {
            if (!Dispatcher.CheckAccess())
            {
                ModBase.RunInUi(RefreshList);
                return;
            }
            this.PanBackupList.Children.Clear();
            var world = CurrentWorld;
            var backupDir = PageWorldLeft.BackupDirectory;
            List<WorldBackupInfo> backups;
            try
            {
                backups = string.IsNullOrWhiteSpace(backupDir) || world is null
                    ? []
                    : WorldBackupService.ListBackups(backupDir);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "读取存档备份列表失败");
                this.LabBackupEmpty.Text = "读取备份列表失败：" + ex.Message;
                this.LabBackupEmpty.Visibility = Visibility.Visible;
                return;
            }
            this.LabBackupEmpty.Text = "这个存档还没有备份。";
            this.LabBackupEmpty.Visibility = backups.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var backup in backups)
                this.PanBackupList.Children.Add(BuildBackupItem(backup));
        }

        private MyListItem BuildBackupItem(WorldBackupInfo backup)
        {
            var title = (backup.IsPreRestore ? "还原前自动备份" : "手动备份") + " · " + backup.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss");
            var info = backup.EntryCount < 0
                ? "备份文件损坏或无法读取"
                : $"{StringUtils.FormatByteSize(backup.SizeBytes)} · {backup.EntryCount} 个文件";
            var item = new MyListItem
            {
                Title = title,
                Info = info,
                Logo = ModBase.Logo.IconButtonSave,
                LogoScale = 0.9d,
                IsScaleAnimationEnabled = false,
                MinPaddingRight = 90,
                Tag = backup
            };
            var buttons = new List<MyIconButton>();
            var restore = new MyIconButton
            {
                Logo = ModBase.Logo.IconButtonRefresh,
                LogoScale = 0.85d,
                Tag = backup,
                ToolTip = "还原到此备份",
                IsEnabled = backup.EntryCount >= 0
            };
            restore.Click += async (_, __) => await RestoreBackupAsync(backup);
            buttons.Add(restore);
            var delete = new MyIconButton
            {
                Logo = ModBase.Logo.IconButtonDelete,
                LogoScale = 0.95d,
                Tag = backup,
                ToolTip = "删除备份"
            };
            delete.Click += (_, __) => DeleteBackup(backup);
            buttons.Add(delete);
            item.Buttons = buttons.ToArray();
            return item;
        }

        private async void BtnBackupNow_Click(object sender, MouseButtonEventArgs e)
        {
            if (BackupRunning)
                return;
            var world = CurrentWorld;
            if (world is null || !Directory.Exists(world.Directory))
            {
                ModMain.Hint("存档文件夹不存在，可能已被移动或删除。", ModMain.HintType.Red);
                return;
            }
            var backupDir = PageWorldLeft.BackupDirectory;
            if (string.IsNullOrWhiteSpace(backupDir))
            {
                ModMain.Hint("当前实例信息无效，无法确定备份目录。", ModMain.HintType.Red);
                return;
            }

            SetBusy(true);
            this.LabBackupStatus.Text = "正在准备备份……";
            try
            {
                var progress = new Progress<WorldBackupProgress>(p =>
                {
                    this.LabBackupStatus.Text = $"{p.Stage}…… {p.Percent:0}%";
                    this.BarBackup.Value = p.Percent;
                });
                var info = await Task.Run(() => WorldBackupService.CreateBackup(world.Directory, backupDir, false, CancellationToken.None, progress));
                this.LabBackupStatus.Text = $"备份完成：{info.FileName}（{StringUtils.FormatByteSize(info.SizeBytes)}，{info.EntryCount} 个文件）";
                ModMain.Hint("存档备份完成。", ModMain.HintType.Green);
                RefreshList();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "创建存档备份失败");
                this.LabBackupStatus.Text = "备份失败：" + ex.Message;
                ModMain.Hint("创建存档备份失败：" + ex.Message, ModMain.HintType.Red);
            }
            finally
            {
                SetBusy(false);
            }
        }

        private void BtnRefreshBackups_Click(object sender, MouseButtonEventArgs e)
        {
            if (BackupRunning)
                return;
            this.LabBackupStatus.Text = "";
            RefreshWorld();
        }

        private void BtnOpenBackupFolder_Click(object sender, MouseButtonEventArgs e)
        {
            var backupDir = PageWorldLeft.BackupDirectory;
            if (string.IsNullOrWhiteSpace(backupDir))
                return;
            try
            {
                Directory.CreateDirectory(backupDir);
                ModBase.OpenExplorer(backupDir);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "打开存档备份目录失败");
                ModMain.Hint("无法打开备份文件夹：" + ex.Message, ModMain.HintType.Red);
            }
        }

        private async Task RestoreBackupAsync(WorldBackupInfo backup)
        {
            if (BackupRunning)
                return;
            var world = CurrentWorld;
            if (world is null || !Directory.Exists(world.Directory))
            {
                ModMain.Hint("存档文件夹不存在，可能已被移动或删除。", ModMain.HintType.Red);
                return;
            }
            var backupDir = PageWorldLeft.BackupDirectory;
            if (string.IsNullOrWhiteSpace(backupDir))
            {
                ModMain.Hint("当前实例信息无效，无法确定备份目录。", ModMain.HintType.Red);
                return;
            }
            if (ModMain.MyMsgBox(
                    $"将用这份备份还原存档：{Environment.NewLine}{backup.FileName}（{backup.CreatedAt:yyyy-MM-dd HH:mm:ss}）{Environment.NewLine}{Environment.NewLine}" +
                    $"当前存档目录里的全部内容会被替换为备份内容，替换前会自动创建一份「还原前自动备份」。{Environment.NewLine}" +
                    $"请确认游戏已完全退出，是否继续？",
                    "还原存档", "继续还原", "取消") != 1)
                return;

            SetBusy(true);
            this.LabBackupStatus.Text = "正在还原存档……";
            try
            {
                var progress = new Progress<WorldBackupProgress>(p =>
                {
                    this.LabBackupStatus.Text = $"{p.Stage}…… {p.Percent:0}%";
                    this.BarBackup.Value = p.Percent;
                });
                var worldDir = world.Directory;
                var result = await Task.Run(() => WorldBackupService.RestoreBackup(backup.FilePath, worldDir, backupDir, true, CancellationToken.None, progress));

                // 还原后重新读取存档摘要，刷新存档列表与其他子页
                try
                {
                    var refreshed = WorldCatalog.Read(worldDir);
                    if (refreshed is not null)
                        PageWorldLeft.World = refreshed;
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "还原后刷新存档摘要失败");
                }
                ModMain.FrmInstanceWorld?.RefreshAll();
                PageWorldLeft.FrmWorldTranslate?.RefreshWorld();
                SetBusy(false);
                RefreshWorld();

                var lines = new List<string>
                {
                    $"已还原 {result.RestoredFiles} 个文件。",
                    result.PreRestoreBackup is null ? "" : "还原前自动备份：" + result.PreRestoreBackup.FileName
                };
                lines.RemoveAll(string.IsNullOrEmpty);
                if (result.Warnings.Count > 0)
                    lines.AddRange(result.Warnings);
                this.LabBackupStatus.Text = string.Join("　", lines);
                ModMain.Hint(result.Warnings.Count > 0 ? "存档还原完成，但有提示信息，详见状态栏。" : "存档还原完成。",
                    result.Warnings.Count > 0 ? ModMain.HintType.Blue : ModMain.HintType.Green);
                return;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "还原存档备份失败");
                this.LabBackupStatus.Text = "还原失败：" + ex.Message;
                ModMain.Hint("还原存档失败：" + ex.Message, ModMain.HintType.Red);
            }
            finally
            {
                SetBusy(false);
            }
        }

        private void DeleteBackup(WorldBackupInfo backup)
        {
            if (BackupRunning)
                return;
            if (ModMain.MyMsgBox($"确定要删除这份备份吗？{Environment.NewLine}{backup.FileName}{Environment.NewLine}{Environment.NewLine}删除后无法恢复。",
                    "删除备份", "删除", "取消") != 1)
                return;
            try
            {
                WorldBackupService.DeleteBackup(backup.FilePath);
                ModMain.Hint("备份已删除。", ModMain.HintType.Blue);
                RefreshList();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "删除存档备份失败");
                ModMain.Hint("删除备份失败：" + ex.Message, ModMain.HintType.Red);
            }
        }

        private void SetBusy(bool busy)
        {
            BackupRunning = busy;
            this.BtnBackupNow.IsEnabled = !busy;
            this.BtnRefreshBackups.IsEnabled = !busy;
            this.PanBackupList.IsEnabled = !busy;
            this.BarBackup.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            if (!busy)
            {
                this.BarBackup.Value = 0;
            }
        }
    }
}