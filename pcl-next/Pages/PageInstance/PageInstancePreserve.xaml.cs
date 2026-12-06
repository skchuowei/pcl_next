using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using MeloongCore;
using MeloongCore.Extensions;
using MeloongCore.Wpf;

namespace PCL
{
    /// <summary>
    /// 实例设置 → 保留文件：显示上次整合包更新中没有被更新的文件，并允许逐项保留 / 不保留。
    /// </summary>
    public partial class PageInstancePreserve
    {
        private ModModpackUpdate.UpdateState State;
        private readonly HashSet<string> ExpandedGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private const int GroupItemLimit = 50;

        public PageInstancePreserve()
        {
            InitializeComponent();
            this.BtnOpenTemp.Click += (_, __) => OpenTemp_Click();
            this.BtnCleanup.Click += (_, __) => Cleanup_Click();
            this.ComboFilter.SelectionChanged += (_, __) => RefreshList();
            this.Loaded += (_, __) => RefreshAll();
            this.PageEnter += () => RefreshAll();
        }

        public void RefreshAll()
        {
            if (!Dispatcher.CheckAccess())
            {
                ModBase.RunInUi(RefreshAll);
                return;
            }
            var Instance = PageInstanceLeft.Instance;
            if (Instance is null || this.PanList is null)
                return;
            try
            {
                State = ModModpackUpdate.LoadLatestState(Instance);
                this.LabInstance.Text = "当前实例：" + Instance.Name;
                if (State is null)
                {
                    this.LabSummary.Text = "该实例还没有通过「检查整合包更新」完成过更新。";
                    this.LabTempRoot.Text = "临时目录：—";
                    this.LabEmpty.Text = "暂无更新记录。请先在实例概览中点击「检查整合包更新」。";
                    this.LabEmpty.Visibility = Visibility.Visible;
                    this.BtnOpenTemp.IsEnabled = false;
                    this.BtnCleanup.IsEnabled = false;
                    this.PanList.Children.Clear();
                    return;
                }
                this.LabSummary.Text = $"上次更新：{State.FromVersion} → {State.ToVersion}（{State.CreatedAt:yyyy-MM-dd HH:mm}）"
                    + Environment.NewLine
                    + $"未更新文件 {State.Files.Count} 个：未处理 {State.PendingCount} · 已保留 {State.KeptCount} · 不保留 {State.DiscardedCount}";
                this.LabTempRoot.Text = "临时目录（原游戏目录文件）：" + State.OldRoot;
                this.BtnOpenTemp.IsEnabled = DirectoryUtils.Exists(State.OldRoot);
                this.BtnCleanup.IsEnabled = State.PendingCount == 0 && DirectoryUtils.Exists(State.StagingRoot);
                RefreshList();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "刷新保留文件页失败");
            }
        }

        private void RefreshList()
        {
            if (this.PanList is null)
                return;
            this.PanList.Children.Clear();
            if (State is null)
                return;
            int Filter = this.ComboFilter.SelectedIndex;
            List<ModModpackUpdate.PreserveEntry> Files = State.Files.Where(f =>
            {
                switch (Filter)
                {
                    case 1:
                        return f.State == ModModpackUpdate.PreserveState.Pending;
                    case 2:
                        return f.State == ModModpackUpdate.PreserveState.Kept;
                    case 3:
                        return f.State == ModModpackUpdate.PreserveState.Discarded;
                    default:
                        return true;
                }
            }).ToList();
            this.LabEmpty.Visibility = Files.Any() ? Visibility.Collapsed : Visibility.Visible;
            this.LabEmpty.Text = State.Files.Count == 0
                ? "上次更新没有产生未更新的文件。"
                : "当前筛选条件下没有文件。";
            foreach (IGrouping<string, ModModpackUpdate.PreserveEntry> Group in Files
                         .GroupBy(f =>
                         {
                             int Index = f.Path.IndexOf('/');
                             return Index < 0 ? "根目录" : f.Path.Substring(0, Index);
                         })
                         .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
            {
                var List = Group.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
                this.PanList.Children.Add(new TextBlock()
                {
                    Text = $"{Group.Key}（{List.Count} 个）",
                    FontSize = 13d,
                    Opacity = 0.6d,
                    Margin = new Thickness(0, 10, 0, 6)
                });
                bool Expanded = ExpandedGroups.Contains(Group.Key);
                foreach (ModModpackUpdate.PreserveEntry Entry in List.Take(Expanded ? int.MaxValue : GroupItemLimit))
                    this.PanList.Children.Add(BuildListItem(Entry));
                if (!Expanded && List.Count > GroupItemLimit)
                {
                    var BtnMore = new MyButton()
                    {
                        Text = $"显示全部 {List.Count} 个",
                        Height = 32d,
                        MinWidth = 140d,
                        Margin = new Thickness(0, 4, 0, 6),
                        HorizontalAlignment = HorizontalAlignment.Left
                    };
                    BtnMore.Click += (_, __) =>
                    {
                        ExpandedGroups.Add(Group.Key);
                        RefreshList();
                    };
                    this.PanList.Children.Add(BtnMore);
                }
            }
        }

        private MyListItem BuildListItem(ModModpackUpdate.PreserveEntry Entry)
        {
            string Folder = Path.GetDirectoryName(Entry.Path.Replace('/', Path.DirectorySeparatorChar)) ?? "";
            if (string.IsNullOrEmpty(Folder))
                Folder = "根目录";
            var Item = new MyListItem()
            {
                Title = Path.GetFileName(Entry.Path),
                Info = $"{Folder} · {StringUtils.FormatByteSize(Entry.Size)} · {StateText(Entry.State)}",
                Logo = Entry.State == ModModpackUpdate.PreserveState.Kept ? ModBase.Logo.IconButtonSave : ModBase.Logo.IconButtonEdit,
                LogoScale = 0.9d,
                IsScaleAnimationEnabled = false,
                MinPaddingRight = 56,
                Tag = Entry,
                ToolTip = Entry.Path
            };
            var BtnModify = new MyIconButton()
            {
                Logo = ModBase.Logo.IconButtonEdit,
                LogoScale = 0.95d,
                Tag = Entry,
                ToolTip = "修改保留设置"
            };
            BtnModify.Click += (_, __) => Modify_Click((ModModpackUpdate.PreserveEntry)BtnModify.Tag);
            Item.Buttons = new[] { BtnModify };
            return Item;
        }

        private static string StateText(ModModpackUpdate.PreserveState State)
        {
            switch (State)
            {
                case ModModpackUpdate.PreserveState.Kept:
                    return "已保留原文件";
                case ModModpackUpdate.PreserveState.Discarded:
                    return "不保留（按最新整合包）";
                default:
                    return "未处理";
            }
        }

        private void Modify_Click(ModModpackUpdate.PreserveEntry Entry)
        {
            var Instance = PageInstanceLeft.Instance;
            if (Instance is null || State is null)
                return;
            if (ModMinecraft.McInstanceLock.IsLocked(Instance))
            {
                ModMain.Hint("该实例正在被修改或运行，暂时无法修改保留设置！", ModMain.HintType.Red);
                return;
            }
            int Choice = ModMain.MyMsgBox(
                $"文件：{Entry.Path}{Environment.NewLine}{Environment.NewLine}"
                + "保留原文件：从临时文件夹把更新前的这个文件复制回游戏目录。" + Environment.NewLine
                + "不保留文件：以最新整合包为准（新包有同路径文件则覆盖，没有则从游戏目录删除）。",
                "修改保留设置", "保留原文件", "不保留文件", "取消");
            try
            {
                if (Choice == 1)
                {
                    string OldFile = Path.Combine(State.OldRoot, Entry.Path.Replace('/', Path.DirectorySeparatorChar));
                    string DefaultFolder = FileUtils.Exists(OldFile) ? (Path.GetDirectoryName(OldFile) ?? State.OldRoot) : State.OldRoot;
                    List<string> Selected = Dialogs.SelectFile("选择要保留的文件（可多选）", true, DefaultFolder);
                    if (Selected.Count == 0)
                        return;
                    int Count = ModModpackUpdate.KeepFiles(State, Selected);
                    ModMain.Hint($"已保留 {Count} 个文件到游戏目录。", ModMain.HintType.Green);
                }
                else if (Choice == 2)
                {
                    ModModpackUpdate.DiscardEntry(State, Entry);
                    ModMain.Hint("已按最新整合包处理该文件。", ModMain.HintType.Green);
                }
                else
                {
                    return;
                }
                RefreshAll();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "修改保留设置失败", LogBehavior.Alert);
            }
        }

        private void OpenTemp_Click()
        {
            if (State is null)
                return;
            try
            {
                ModBase.OpenExplorer(State.OldRoot);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "打开整合包更新临时目录失败", LogBehavior.Toast);
            }
        }

        private void Cleanup_Click()
        {
            var Instance = PageInstanceLeft.Instance;
            if (Instance is null || State is null)
                return;
            if (ModMinecraft.McInstanceLock.IsLocked(Instance))
            {
                ModMain.Hint("该实例正在被修改或运行，暂时无法清理临时文件！", ModMain.HintType.Red);
                return;
            }
            if (State.PendingCount > 0)
            {
                ModMain.Hint($"还有 {State.PendingCount} 个文件未处理，不能清理临时目录。", ModMain.HintType.Red);
                return;
            }
            if (ModMain.MyMsgBox(
                    "确定要删除本次更新的临时目录吗？" + Environment.NewLine
                    + "更新前的整合包备份仍保留在备份页，删除后仍可从备份还原，但「保留原文件」将不再可用。",
                    "清理临时文件", "清理", "取消", IsWarn: true) != 1)
                return;
            try
            {
                ModModpackUpdate.Cleanup(State);
                State = null;
                ModMain.Hint("临时文件已清理。", ModMain.HintType.Green);
                RefreshAll();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "清理整合包更新临时目录失败", LogBehavior.Alert);
            }
        }
    }
}
