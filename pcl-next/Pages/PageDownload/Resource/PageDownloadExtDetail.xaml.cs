using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MeloongCore;

namespace PCL
{
    /// <summary>
    /// 扩展详情页。版式参考 nex 的插件详情（头部信息卡 + 安装卡 + 说明卡），
    /// 但去掉 README 渲染——索引里不含正文，装 Markdown 引擎只为一个空区块不值得。
    /// </summary>
    public partial class PageDownloadExtDetail
    {
        private ExtMarketEntry _entry;
        private bool _installing;

        public PageDownloadExtDetail()
        {
            InitializeComponent();
            PageEnter += OnPageEnter;
        }

        private void OnPageEnter()
        {
            var additional = ModMain.FrmMain?.PageCurrent.Additional as object[];
            if (additional is null || additional.Length == 0 || additional[0] is not ExtMarketEntry entry)
            {
                Logger.Warn("[ExtMarket] 详情页没有拿到条目参数");
                return;
            }

            if (_entry == entry)
            {
                RefreshInstallState();
                return;
            }

            _entry = entry;
            Render();
        }

        #region 渲染

        private void Render()
        {
            var entry = _entry;
            LabName.Text = entry.Name;
            LabDescription.Text = entry.Description;
            LabMetadata.Text =
                $"v{entry.Version} · {entry.DisplayAuthor} · 更新 {ShortTime(entry.UpdatedAt)} · 下载 {entry.Downloads}";

            PanBadges.Children.Clear();
            AddBadge(entry.IsCodeLevel ? "L1 代码级" : "L0 声明式");
            AddBadge(entry.Source == "topic" ? "主题发现" : "官方索引");
            foreach (string tag in entry.Tags) AddBadge(tag);

            LabInfo.Text = string.Join("\n", new[]
            {
                "扩展 ID：" + entry.Id,
                "仓库：" + entry.Repository,
                "清单地址：" + entry.ManifestUrl,
                "扩展包：" + (string.IsNullOrEmpty(entry.PackageUrl) ? "（无）" : entry.PackageUrl),
                "SHA-256：" + (string.IsNullOrEmpty(entry.Sha256) ? "（无）" : entry.Sha256)
            });

            LabInstallHint.Text = entry.IsCodeLevel
                ? "这是代码级扩展（L1）。安装后还需要到「设置 → 扩展」里开启「允许扩展执行代码」，它才会加载；开启前它只是躺在扩展目录里。"
                : "这是声明式扩展（L0），安装后立即生效：只补充下载镜像 / 启动参数 / 外部工具入口，不加载任何代码。";

            if (!entry.Installable && !string.IsNullOrEmpty(entry.Note))
                LabInstallHint.Text = entry.Note;

            BtnInstall.Text = entry.Installable ? "安装此扩展" : "不可安装";
            RefreshInstallState();
        }

        private void AddBadge(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var border = new Border
            {
                Background = new ModBase.MyColor("#11000000"),
                Padding = new Thickness(5d, 2d, 5d, 2d),
                CornerRadius = new CornerRadius(3d),
                Margin = new Thickness(0d, 0d, 5d, 4d)
            };
            border.Child = new TextBlock
            {
                Text = text,
                Foreground = new ModBase.MyColor("#868686"),
                FontSize = 11d
            };
            PanBadges.Children.Add(border);
        }

        private static string ShortTime(string value)
        {
            if (string.IsNullOrEmpty(value)) return "—";
            return value.Length >= 10 ? value.Substring(0, 10) : value;
        }

        private void RefreshInstallState()
        {
            if (_entry is null) return;

            var installed = ExtStore.Records.FirstOrDefault(
                record => string.Equals(record.Id, _entry.Id, StringComparison.OrdinalIgnoreCase));
            bool isInstalled = installed is not null;

            BtnUninstall.Visibility = isInstalled ? Visibility.Visible : Visibility.Collapsed;
            if (isInstalled)
            {
                LabInstallState.Text = $"已安装 v{installed.DisplayVersion}" + (installed.IsActive ? "（生效中）" : "（未启用）");
                BtnInstall.IsEnabled = false;
                return;
            }

            LabInstallState.Text = "";
            BtnInstall.IsEnabled = _entry.IsValid && _entry.Installable && !_installing;
        }

        #endregion

        #region 操作

        private void BtnInstall_Click(object sender, MouseButtonEventArgs e)
        {
            if (_entry is null || _installing) return;
            var entry = _entry;

            if (!entry.IsValid)
            {
                ModMain.MyMsgBox("该条目未通过校验：" + entry.Error, "无法安装", IsWarn: true);
                return;
            }

            if (entry.IsCodeLevel &&
                ModMain.MyMsgBox(
                    $"「{entry.Name}」是代码级扩展（L1），安装后可以给启动器打 Harmony 补丁。" + "\n" +
                    "它在开启代码执行之前不会生效，但仍建议只安装来源可信的扩展。" + "\n\n" +
                    "确认下载并安装吗？",
                    "安装代码级扩展", Button2: "取消", IsWarn: true) != 1)
                return;

            _installing = true;
            BtnInstall.IsEnabled = false;
            LabInstallState.Text = "正在下载…";

            ModBase.RunInNewThread(() =>
            {
                try
                {
                    string installedId = ExtMarketInstall.Install(entry,
                        stage => ModBase.RunInUi(() => LabInstallState.Text = stage));

                    ModBase.RunInUi(() =>
                    {
                        _installing = false;
                        Logger.Info($"[ExtMarket] 安装完成：{installedId}");
                        ModMain.Hint($"已安装扩展「{entry.Name}」", ModMain.HintType.Green, false);
                        RefreshInstallState();
                    });
                }
                catch (Exception ex)
                {
                    ModBase.RunInUi(() =>
                    {
                        _installing = false;
                        LabInstallState.Text = "安装失败";
                        BtnInstall.IsEnabled = true;
                        ModMain.MyMsgBox("安装失败：" + "\n" + ex.Message, "扩展安装失败", IsWarn: true);
                    });
                }
            }, "ExtMarket Install");
        }

        private void BtnUninstall_Click(object sender, MouseButtonEventArgs e)
        {
            if (_entry is null) return;
            if (ModMain.MyMsgBox(
                    $"确定要卸载扩展「{_entry.Name}」吗？" + "\n" +
                    "扩展目录会被删除；若目录仍被扩展占用，会在下次启动时清理。",
                    "卸载确认", Button2: "取消", IsWarn: true) != 1)
                return;

            if (!ExtStore.Uninstall(_entry.Id))
            {
                ModMain.MyMsgBox("卸载失败。请确认没有程序正在占用该扩展目录后重试。", "卸载失败", IsWarn: true);
                return;
            }

            ModMain.Hint("扩展已卸载", ModMain.HintType.Green, false);
            RefreshInstallState();
        }

        private void BtnRepository_Click(object sender, MouseButtonEventArgs e)
        {
            if (_entry is null || string.IsNullOrEmpty(_entry.Repository)) return;
            ModBase.OpenWebsite(_entry.Repository);
        }

        private void BtnCopyId_Click(object sender, MouseButtonEventArgs e)
        {
            if (_entry is null) return;
            ModBase.ClipboardSet(_entry.Id, true);
        }

        #endregion
    }
}
