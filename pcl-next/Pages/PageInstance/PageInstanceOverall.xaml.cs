using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using MeloongCore;
using MeloongCore.Extensions;
using MeloongCore.Wpf;
using MeloongCore.Wpf.Extensions;
using Microsoft.VisualBasic;
using Microsoft.VisualBasic.CompilerServices;
using Newtonsoft.Json.Linq;
using PCLCS;

namespace PCL
{
    public partial class PageInstanceOverall
    {

        private bool IsLoad = false;

        public PageInstanceOverall()
        {
            InitializeComponent();
            this.ComboDisplayType.SelectionChanged += (p1, p2) => ComboDisplayType_SelectionChanged((object)p1, (SelectionChangedEventArgs)p2);
            this.BtnDisplayDesc.Click += (p1, p2) => BtnDisplayDesc_Click((object)p1, (EventArgs)p2);
            this.BtnDisplayRename.Click += (p1, p2) => BtnDisplayRename_Click((object)p1, (EventArgs)p2);
            this.ItemDisplayLogoCustom.PreviewMouseLeftButtonUp += (p1, p2) => ComboDisplayLogo_SelectionChanged();
            this.ComboDisplayLogo.SelectionChanged += (p1, p2) => ComboDisplayLogo_SelectionChanged();
            this.BtnDisplayStar.Click += (p1, p2) => BtnDisplayStar_Click((object)p1, (EventArgs)p2);
            this.BtnFolderVersion.Click += (p1, p2) => BtnFolderVersion_Click();
            this.BtnFolderSaves.Click += (p1, p2) => BtnFolderSaves_Click();
            this.BtnFolderMods.Click += (p1, p2) => BtnFolderMods_Click();
            this.BtnFolderScreen.Click += (p1, p2) => BtnFolderScreen_Click((object)p1, (MouseButtonEventArgs)p2);
            this.BtnManageScript.Click += (p1, p2) => BtnManageScript_Click();
            this.BtnManageCheck.Click += (p1, p2) => BtnManageCheck_Click((object)p1, (EventArgs)p2);
            this.BtnManageDelete.Click += (p1, p2) => BtnManageDelete_Click((object)p1, (EventArgs)p2);
            this.BtnModpackUpdate.Click += (p1, p2) => BtnModpackUpdate_Click();
            this.BtnModpackSource.Click += (p1, p2) => BtnModpackSource_Click();
            this.Loaded += PageSetupLaunch_Loaded;
        }
        private void PageSetupLaunch_Loaded(object sender, RoutedEventArgs e)
        {

            // 重复加载部分
            this.PanBack.ScrollToHome();

            // 更新设置
            Reload();

            // 非重复加载部分
            if (IsLoad)
                return;
            IsLoad = true;
            this.PanDisplay.TriggerForceResize();

        }

        public MyListItem InstanceHeaderItem;
        /// <summary>
    /// 确保当前页面上的信息已正确显示。
    /// </summary>
        public void Reload()
        {
            if (PageInstanceLeft.Instance is null)
            {
                Logger.Warn("刷新实例总览时尚未选择 Minecraft 实例");
                return;
            }
            ModAnimation.AniControlEnabled += 1;

            // 刷新设置项目
            this.ComboDisplayType.SelectedIndex = Conversions.ToInteger(ModBase.ReadIni(PageInstanceLeft.Instance.PathVersion + @"PCL\Setup.ini", "DisplayType", ((int)ModMinecraft.McInstanceCardType.Auto).ToString()));
            this.BtnDisplayStar.Text = PageInstanceLeft.Instance.IsStar ? "从收藏夹中移除" : "加入收藏夹";
            this.BtnFolderMods.Visibility = PageInstanceLeft.Instance.Modable ? Visibility.Visible : Visibility.Collapsed;
            // 刷新版本显示
            this.PanDisplayItem.Children.Clear();
            InstanceHeaderItem = PageInstanceLeft.Instance.ToListItem().Init();
            InstanceHeaderItem.IsHitTestVisible = false;
            this.PanDisplayItem.Children.Add(InstanceHeaderItem);
            ModMain.FrmMain.PageNameRefresh();
            // 刷新版本图标
            this.ComboDisplayLogo.SelectedIndex = 0;
            string Logo = ModBase.ReadIni(PageInstanceLeft.Instance.PathVersion + @"PCL\Setup.ini", "Logo", "");
            bool LogoCustom = Conversions.ToBoolean(ModBase.ReadIni(PageInstanceLeft.Instance.PathVersion + @"PCL\Setup.ini", "LogoCustom", "False"));
            if (LogoCustom)
            {
                foreach (MyComboBoxItem Selection in this.ComboDisplayLogo.Items)
                {
                    if (Conversions.ToBoolean(Operators.ConditionalCompareObjectEqual(Selection.Tag, Logo, false)) || Conversions.ToBoolean(Operators.ConditionalCompareObjectEqual(Selection.Tag, @"PCL\Logo.png", false)) && Logo.EndsWithF(@"PCL\Logo.png"))
                    {
                        this.ComboDisplayLogo.SelectedItem = Selection;
                        break;
                    }
                }
            }

            ModAnimation.AniControlEnabled -= 1;

            RefreshInstanceInfo();
        }

        #region 卡片：实例信息

        /// <summary>
    /// 装配概览页「实例信息」卡：本地信息行（启动次数 / 整合包版本 / MC 版本 / 加载器）+ 后台拉取的在线整合包卡。
    /// </summary>
        private void RefreshInstanceInfo()
        {
            var Instance = PageInstanceLeft.Instance;
            if (Instance is null)
            {
                Logger.Warn("刷新实例信息时尚未选择 Minecraft 实例");
                return;
            }
            string InstanceIni = Instance.PathVersion + @"PCL\Setup.ini";
            PanInfo.Children.Clear();

            // 启动次数
            int LaunchCount = Conversions.ToInteger(ModBase.ReadIni(InstanceIni, "VersionLaunchCount", "0"));
            AddInfoRow("启动次数",
                LaunchCount > 0 ? $"已启动 {LaunchCount} 次" : "从未启动",
                LaunchCount > 0
                    ? "pack://application:,,,/images/Blocks/RedstoneLampOn.png"
                    : "pack://application:,,,/images/Blocks/RedstoneLampOff.png");

            // 整合包版本（仅在安装时留存了版本号时显示）
            string PackVersion = ModBase.ReadIni(InstanceIni, "VersionModpackVersion", "");
            if (!string.IsNullOrEmpty(PackVersion))
                AddInfoRow("整合包版本", PackVersion, "pack://application:,,,/images/Blocks/CommandBlock.png");

            // Minecraft 版本
            var McVer = Instance.Version;
            AddInfoRow("Minecraft", McVer.VanillaName, "pack://application:,,,/images/Blocks/Grass.png");

            // 已安装的 Mod 加载器及版本
            AddLoaderRow(ModLoaders.Forge, McVer, "pack://application:,,,/images/Blocks/GoldBlock.png");
            AddLoaderRow(ModLoaders.NeoForge, McVer, "pack://application:,,,/images/Blocks/NeoForge.png");
            AddLoaderRow(ModLoaders.Fabric, McVer, "pack://application:,,,/images/Blocks/Fabric.png");
            AddLoaderRow(ModLoaders.LiteLoader, McVer, "pack://application:,,,/images/Blocks/Egg.png");
            if (!string.IsNullOrEmpty(McVer.OptiFine))
                AddInfoRow("OptiFine", McVer.OptiFine, "pack://application:,,,/images/Blocks/OptiFabric.png");

            // 在线整合包卡：仅 CF / Modrinth 留存了工程 ID 时后台拉取
            string PackId = ModBase.ReadIni(InstanceIni, "VersionModpackId", "");
            string PackSource = ModBase.ReadIni(InstanceIni, "VersionModpackSource", "");
            PanModpack.Content = null;
            PanModpack.Visibility = Visibility.Collapsed;

            // 在线更新入口：有来源时检查更新；手动导入但没有来源时提供“配置数据源”
            PanModpackUpdate.Visibility = Visibility.Collapsed;
            BtnModpackSource.Visibility = Visibility.Collapsed;
            bool IsOnlineSource = ModModpackUpdate.TryGetSource(Instance, out var UpdateSource);
            bool IsIndie = PathUtils.IsSame(PathUtils.AddSlashSuffix(Instance.PathVersion), PathUtils.AddSlashSuffix(Instance.PathIndie));
            if (IsOnlineSource)
            {
                PanModpackUpdate.Visibility = Visibility.Visible;
                BtnModpackUpdate.Text = "检查整合包更新";
                BtnModpackUpdate.IsEnabled = IsIndie;
                BtnModpackSource.Visibility = Visibility.Visible;
                BtnModpackSource.IsEnabled = true;
                this.LabModpackUpdate.Text = IsIndie
                    ? $"来源：{UpdateSource.Platform} · 当前版本 {(string.IsNullOrEmpty(UpdateSource.VersionName) ? "未知版本（将按最新版本检查）" : UpdateSource.VersionName)}"
                    : "该实例未开启版本隔离，无法在线更新整合包。";
            }
            else if (ModModpackUpdate.IsModpackInstance(Instance))
            {
                PanModpackUpdate.Visibility = Visibility.Visible;
                BtnModpackUpdate.Text = "配置数据源";
                BtnModpackUpdate.IsEnabled = true;
                BtnModpackSource.Visibility = Visibility.Collapsed;
                this.LabModpackUpdate.Text = IsIndie
                    ? "未配置在线来源，无法检查更新。可粘贴 CurseForge / Modrinth 整合包链接。"
                    : "未配置在线来源；该实例未开启版本隔离，更新前需要开启版本隔离。";
            }

            if (string.IsNullOrEmpty(PackId) || PackSource != "CurseForge" && PackSource != "Modrinth")
                return;
            var Platform = (ResourcePlatforms)Enum.Parse(typeof(ResourcePlatforms), PackSource);
            string InstancePath = Instance.PathVersion;
            ModBase.RunInNewThread(() =>
            {
                try
                {
                    var Project = ResourceProject.FromProjectIds(new[] { PackId }, Platform).FirstOrDefault();
                    if (Project is null)
                    {
                        Logger.Info($"未从 {PackSource} 获取到整合包工程：{PackId}");
                        return;
                    }
                    ModBase.RunInUi(() =>
                    {
                        // 页面已切换到其他实例时，丢弃过期结果
                        if (PageInstanceLeft.Instance is null || !PathUtils.IsSame(PageInstanceLeft.Instance.PathVersion, InstancePath))
                            return;
                        var Item = Project.ToResourceItem(false, false).Init();
                        Item.IsHitTestVisible = false; // 实例页仅展示，不跳转资源详情
                        PanModpack.Content = Item;
                        PanModpack.Visibility = Visibility.Visible;
                    });
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, $"获取整合包在线信息失败（{PackId}）");
                }
            }, "实例整合包信息");
        }

        /// <summary>
        /// 检查并启动整合包在线更新。检查走后台线程，确认后再交给更新内核。
        /// </summary>
        private void BtnModpackUpdate_Click()
        {
            var Instance = PageInstanceLeft.Instance;
            if (Instance is null)
                return;
            if (!ModModpackUpdate.TryGetSource(Instance, out _))
            {
                ConfigureModpackSource(Instance);
                return;
            }
            if (ModMinecraft.McInstanceLock.IsLocked(Instance))
            {
                ModMain.Hint("该实例正在被修改或运行，请稍后再更新整合包！", ModMain.HintType.Red);
                return;
            }
            string InstancePath = Instance.PathVersion;
            this.BtnModpackUpdate.IsEnabled = false;
            this.LabModpackUpdate.Text = "正在检查整合包更新...";
            ModBase.RunInNewThread(() =>
            {
                try
                {
                    ModModpackUpdate.UpdateCheckResult Check = ModModpackUpdate.CheckForUpdate(Instance);
                    ModBase.RunInUi(() =>
                    {
                        if (PageInstanceLeft.Instance is null || !PathUtils.IsSame(PageInstanceLeft.Instance.PathVersion, InstancePath))
                            return;
                        this.BtnModpackUpdate.IsEnabled = true;
                        this.LabModpackUpdate.Text = $"来源：{Check.Source.Platform} · 当前版本 {Check.CurrentVersion}";
                        if (!Check.IsNewer)
                        {
                            ModMain.Hint($"当前已是最新整合包版本：{Check.LatestVersion}", ModMain.HintType.Blue);
                            return;
                        }
                        if (ModMain.MyMsgBox(
                                $"发现新的整合包版本：{Check.CurrentVersion} → {Check.LatestVersion}{Environment.NewLine}{Environment.NewLine}"
                                + "更新时会先在实例内临时目录下载并校验新整合包，然后自动备份原整合包与存档、设置等用户信息；"
                                + "校验通过后才会替换游戏目录。更新完成后可在「实例设置 → 保留文件」中处置没有被更新包覆盖的文件。"
                                + Environment.NewLine + Environment.NewLine + "是否立即更新？",
                                "整合包更新", "立即更新", "取消", IsWarn: true) != 1)
                            return;
                        if (!ModModpackUpdate.StartUpdate(Instance, Check))
                            this.LabModpackUpdate.Text = $"来源：{Check.Source.Platform} · 当前版本 {Check.CurrentVersion}";
                        else
                            this.LabModpackUpdate.Text = "更新任务已启动，可在任务列表查看进度。";
                    });
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, $"检查整合包更新失败（{Instance.Name}）");
                    ModBase.RunInUi(() =>
                    {
                        if (PageInstanceLeft.Instance is null || !PathUtils.IsSame(PageInstanceLeft.Instance.PathVersion, InstancePath))
                            return;
                        this.BtnModpackUpdate.IsEnabled = true;
                        this.LabModpackUpdate.Text = "检查整合包更新失败，详情见 PCL 日志。";
                        ModMain.Hint("检查整合包更新失败：" + ex.Message, ModMain.HintType.Red);
                    });
                }
            }, "检查整合包更新");
        }

        private void BtnModpackSource_Click()
        {
            var Instance = PageInstanceLeft.Instance;
            if (Instance is null)
                return;
            ConfigureModpackSource(Instance);
        }

        /// <summary>
        /// 手动导入的整合包没有来源信息时，让用户粘贴 CurseForge / Modrinth 链接，
        /// 解析工程与版本后写入 PCL\Setup.ini。
        /// </summary>
        private void ConfigureModpackSource(ModMinecraft.McInstance Instance)
        {
            if (Instance is null)
                return;
            string DefaultInput = ModModpackUpdate.GetSourceUrl(Instance);
            string Input = ModMain.MyMsgBoxInput(
                "配置整合包数据源",
                "粘贴 CurseForge 或 Modrinth 的整合包项目页、版本页或文件页链接。" + Environment.NewLine
                + "也可以直接输入 cf:项目ID 或 modrinth:slug；带版本页 / 文件页的链接会记录该版本，"
                + "只填项目页则按最新版本检查更新。" + Environment.NewLine + Environment.NewLine
                + "配置只写入当前实例的 PCL\\Setup.ini，不会改动游戏文件。",
                DefaultInput,
                null,
                "https://www.curseforge.com/minecraft/modpacks/... 或 https://modrinth.com/modpack/...",
                "解析并保存",
                "取消");
            if (string.IsNullOrWhiteSpace(Input))
                return;
            if (!ModModpackUpdate.TryParseSourceUrl(Input, out _, out string ParseError))
            {
                ModMain.Hint(ParseError, ModMain.HintType.Red);
                return;
            }

            string InstancePath = Instance.PathVersion;
            this.BtnModpackUpdate.IsEnabled = false;
            this.BtnModpackSource.IsEnabled = false;
            this.LabModpackUpdate.Text = "正在解析整合包数据源...";
            ModBase.RunInNewThread(() =>
            {
                try
                {
                    ModModpackUpdate.SourceResolveResult Resolved = ModModpackUpdate.ResolveSourceFromUrl(Input);
                    ModBase.RunInUi(() =>
                    {
                        if (PageInstanceLeft.Instance is null || !PathUtils.IsSame(PageInstanceLeft.Instance.PathVersion, InstancePath))
                            return;
                        string VersionText = string.IsNullOrEmpty(Resolved.Source.VersionName)
                            ? "未指定版本（之后按最新版本检查更新）"
                            : Resolved.Source.VersionName;
                        string Caption = $"已识别整合包来源：{Resolved.Source.Platform} · {Resolved.ProjectName}"
                                         + Environment.NewLine + Environment.NewLine
                                         + $"工程 ID：{Resolved.Source.ProjectId}" + Environment.NewLine
                                         + $"当前版本：{VersionText}" + Environment.NewLine + Environment.NewLine
                                         + $"是否保存到实例“{Instance.Name}”？";
                        if (ModMain.MyMsgBox(Caption, "配置整合包数据源", "保存", "取消") != 1)
                        {
                            Reload();
                            return;
                        }
                        ModModpackUpdate.SaveSource(Instance, Resolved.Source, Resolved.Url);
                        ModMain.Hint("整合包数据源已保存，可以开始检查更新。", ModMain.HintType.Blue);
                        Reload();
                    });
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, $"解析整合包数据源失败（{Instance.Name}）");
                    ModBase.RunInUi(() =>
                    {
                        if (PageInstanceLeft.Instance is null || !PathUtils.IsSame(PageInstanceLeft.Instance.PathVersion, InstancePath))
                            return;
                        Reload();
                        ModMain.Hint("解析整合包数据源失败：" + ex.Message, ModMain.HintType.Red);
                    });
                }
            }, "解析整合包数据源");
        }

        private void AddInfoRow(string Title, string Info, string Logo)
        {
            var Row = new MyListItem
            {
                Title = Title,
                Info = Info,
                Logo = Logo,
                Height = 36d,
                IsHitTestVisible = false
            };
            PanInfo.Children.Add(Row);
        }

        private void AddLoaderRow(ModLoaders Loader, McVersion Version, string Logo)
        {
            if (!Version.ModLoaders.HasFlagF(Loader))
                return;
            string LoaderVersion = Version.ModLoaderVersions.TryGetValue(Loader, out var VersionText) ? VersionText : "未知版本";
            AddInfoRow(Loader.ToString(),
                string.IsNullOrEmpty(LoaderVersion) || LoaderVersion == "未知版本" ? "未知版本" : LoaderVersion,
                Logo);
        }

        #endregion

        #region 卡片：个性化

        // 版本分类
        private void ComboDisplayType_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(IsLoad && ModAnimation.AniControlEnabled == 0))
                return;
            if (this.ComboDisplayType.SelectedIndex != 1)
            {
                // 改为不隐藏
                try
                {
                    // 若设置分类为可安装 Mod，则显示正常的 Mod 管理页面
                    ModBase.WriteIni(PageInstanceLeft.Instance.PathVersion + @"PCL\Setup.ini", "DisplayType", this.ComboDisplayType.SelectedIndex.ToString());
                    PageInstanceLeft.Instance.DisplayType = (ModMinecraft.McInstanceCardType)Conversions.ToInteger(ModBase.ReadIni(PageInstanceLeft.Instance.PathVersion + @"PCL\Setup.ini", "DisplayType", ((int)ModMinecraft.McInstanceCardType.Auto).ToString()));
                    ModMain.FrmInstanceLeft.RefreshModDisabled();

                    ModBase.WriteIni(ModMinecraft.McFolderSelected + "PCL.ini", "InstanceCache", ""); // 要求刷新缓存
                    ModLoader.LoaderFolderRun(ModMinecraft.McInstanceListLoader, ModMinecraft.McFolderSelected, ModLoader.LoaderFolderRunType.ForceRun, MaxDepth: 1, ExtraPath: @"versions\");
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, $"修改版本分类失败（{PageInstanceLeft.Instance.Name}）");
                }
                Reload(); // 更新 “打开 Mod 文件夹” 按钮
            }
            else
            {
                // 改为隐藏
                try
                {
                    if (!Settings.Get<bool>("HintHide"))
                    {
                        if (ModMain.MyMsgBox("确认要从版本列表中隐藏该版本吗？隐藏该版本后，它将不再出现于 PCL Next 显示的版本列表中。" + Constants.vbCrLf + "此后，在版本列表页面按下 F11 才可以查看被隐藏的版本。", "隐藏版本提示", Button2: "取消") != 1)
                        {
                            this.ComboDisplayType.SelectedIndex = 0;
                            return;
                        }
                        Settings.Set("HintHide", true);
                    }
                    ModBase.WriteIni(PageInstanceLeft.Instance.PathVersion + @"PCL\Setup.ini", "DisplayType", ((int)ModMinecraft.McInstanceCardType.Hidden).ToString());
                    ModBase.WriteIni(ModMinecraft.McFolderSelected + "PCL.ini", "InstanceCache", ""); // 要求刷新缓存
                    ModLoader.LoaderFolderRun(ModMinecraft.McInstanceListLoader, ModMinecraft.McFolderSelected, ModLoader.LoaderFolderRunType.ForceRun, MaxDepth: 1, ExtraPath: @"versions\");
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, $"隐藏版本 {PageInstanceLeft.Instance.Name} 失败");
                }
            }
        }

        // 更改描述
        private void BtnDisplayDesc_Click(object sender, EventArgs e)
        {
            try
            {
                string OldInfo = ModBase.ReadIni(PageInstanceLeft.Instance.PathVersion + @"PCL\Setup.ini", "CustomInfo");
                string NewInfo = ModMain.MyMsgBoxInput("更改描述", "修改版本的描述文本，留空则使用 PCL Next 的默认描述。", OldInfo, new System.Collections.ObjectModel.Collection<ValidateType>(), "默认描述");
                if (NewInfo is not null && (OldInfo ?? "") != (NewInfo ?? ""))
                    ModBase.WriteIni(PageInstanceLeft.Instance.PathVersion + @"PCL\Setup.ini", "CustomInfo", NewInfo);
                PageInstanceLeft.Instance = new ModMinecraft.McInstance(PageInstanceLeft.Instance.Name).Load();
                Reload();
                ModLoader.LoaderFolderRun(ModMinecraft.McInstanceListLoader, ModMinecraft.McFolderSelected, ModLoader.LoaderFolderRunType.ForceRun, MaxDepth: 1, ExtraPath: @"versions\");
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"版本 {PageInstanceLeft.Instance.Name} 描述更改失败", LogBehavior.Alert);
            }
        }

        // 重命名版本
        private void BtnDisplayRename_Click(object sender, EventArgs e)
        {
            try
            {
                if (ModMinecraft.McInstanceLock.IsLocked(PageInstanceLeft.Instance))
                {
                    ModMain.Hint("该版本正在被修改，请稍后再重命名！", ModMain.HintType.Red);
                    return;
                }
                // 确认输入的新名称
                string OldName = PageInstanceLeft.Instance.Name;
                // 修改此部分的同时修改快速安装的版本名检测*
                string NewName = ModMain.MyMsgBoxInput("重命名版本", "", OldName, new System.Collections.ObjectModel.Collection<ValidateType>() { new ValidateFolderName(ModMinecraft.McFolderSelected + "versions", IgnoreList: new List<string>() { OldName }) });
                if (string.IsNullOrWhiteSpace(NewName))
                    return;
                var NewInstance = PageInstanceLeft.Instance.Rename(NewName);
                // 刷新与提示
                ModMain.Hint("重命名成功！", ModMain.HintType.Green);
                PageInstanceLeft.Instance = NewInstance;
                if (!(ModMinecraft.McInstanceSelected == null) && ModMinecraft.McInstanceSelected.Equals(PageInstanceLeft.Instance))
                    ModBase.WriteIni(ModMinecraft.McFolderSelected + "PCL.ini", "Version", NewName);
                Reload();
                ModLoader.LoaderFolderRun(ModMinecraft.McInstanceListLoader, ModMinecraft.McFolderSelected, ModLoader.LoaderFolderRunType.ForceRun, MaxDepth: 1, ExtraPath: @"versions\");
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "重命名版本失败", LogBehavior.Alert);
            }
        }

        // 版本图标
        private void ComboDisplayLogo_SelectionChanged()
        {
            if (!(IsLoad && ModAnimation.AniControlEnabled == 0))
                return;
            if (this.ComboDisplayLogo.SelectedItem is null || PageInstanceLeft.Instance is null)
            {
                Logger.Warn("更改实例图标时，选择项或实例尚未就绪");
                return;
            }
            // 选择 自定义 时修改图片
            try
            {
                if (object.ReferenceEquals(this.ComboDisplayLogo.SelectedItem, this.ItemDisplayLogoCustom))
                {
                    string FileName = Dialogs.SelectFile("选择图片", false, filter: new[] { (new[] { "png", "jpeg", "jpg", "gif", "webp" }, "常用图片文件") }).FirstOrDefault();
                    if (string.IsNullOrEmpty(FileName))
                    {
                        Reload(); // 还原选项
                        return;
                    }
                    FileUtils.Copy(FileName, PageInstanceLeft.Instance.PathVersion + @"PCL\Logo.png");
                }
                else
                {
                    FileUtils.Delete(PageInstanceLeft.Instance.PathVersion + @"PCL\Logo.png");
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"更改自定义版本图标失败（{PageInstanceLeft.Instance.Name}）");
            }
            // 进行更改
            try
            {
                string NewLogo = Conversions.ToString(((dynamic)this.ComboDisplayLogo.SelectedItem).Tag);
                ModBase.WriteIni(PageInstanceLeft.Instance.PathVersion + @"PCL\Setup.ini", "Logo", NewLogo);
                ModBase.WriteIni(PageInstanceLeft.Instance.PathVersion + @"PCL\Setup.ini", "LogoCustom", Conversions.ToString(!string.IsNullOrEmpty(NewLogo)));
                // 刷新显示
                ModBase.WriteIni(ModMinecraft.McFolderSelected + "PCL.ini", "InstanceCache", ""); // 要求刷新缓存
                PageInstanceLeft.Instance = new ModMinecraft.McInstance(PageInstanceLeft.Instance.Name).Load();
                Reload();
                ModLoader.LoaderFolderRun(ModMinecraft.McInstanceListLoader, ModMinecraft.McFolderSelected, ModLoader.LoaderFolderRunType.ForceRun, MaxDepth: 1, ExtraPath: @"versions\");
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"更改版本图标失败（{PageInstanceLeft.Instance.Name}）");
            }
        }

        // 收藏夹
        private void BtnDisplayStar_Click(object sender, EventArgs e)
        {
            try
            {
                ModBase.WriteIni(PageInstanceLeft.Instance.PathVersion + @"PCL\Setup.ini", "IsStar", Conversions.ToString(!PageInstanceLeft.Instance.IsStar));
                PageInstanceLeft.Instance = new ModMinecraft.McInstance(PageInstanceLeft.Instance.Name).Load();
                Reload();
                ModMinecraft.McInstanceListForceRefresh = true;
                ModLoader.LoaderFolderRun(ModMinecraft.McInstanceListLoader, ModMinecraft.McFolderSelected, ModLoader.LoaderFolderRunType.ForceRun, MaxDepth: 1, ExtraPath: @"versions\");
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"版本 {PageInstanceLeft.Instance.Name} 收藏状态更改失败", LogBehavior.Alert);
            }
        }

        #endregion

        #region 卡片：快捷方式

        // 版本文件夹
        private void BtnFolderVersion_Click()
        {
            OpenInstanceFolder(PageInstanceLeft.Instance);
        }
        public static void OpenInstanceFolder(ModMinecraft.McInstance Instance)
        {
            ModBase.OpenExplorer(Instance.PathVersion);
        }

        // 存档文件夹
        private void BtnFolderSaves_Click()
        {
            string Folder = PageInstanceLeft.Instance.PathIndie + @"saves\";
            DirectoryUtils.Create(Folder);
            ModBase.OpenExplorer(Folder);
        }

        // Mod 文件夹
        private void BtnFolderMods_Click()
        {
            string Folder = PageInstanceLeft.Instance.PathIndie + @"mods\";
            DirectoryUtils.Create(Folder);
            ModBase.OpenExplorer(Folder);
        }

        // 截图文件夹
        private void BtnFolderScreen_Click(object sender, MouseButtonEventArgs e)
        {
            string Folder = PageInstanceLeft.Instance.PathIndie + @"screenshots\";
            DirectoryUtils.Create(Folder);
            ModBase.OpenExplorer(Folder);
        }

        #endregion

        #region 卡片：管理

        // 导出启动脚本
        private void BtnManageScript_Click()
        {
            try
            {
                // 弹窗要求指定脚本的保存位置
                string SavePath = Dialogs.SaveFile("选择脚本保存位置", "启动 " + PageInstanceLeft.Instance.Name + ".bat", filter: new[] { ("bat", "批处理文件") });
                if (SavePath is null)
                    return;
                // 检查中断（等玩家选完弹窗指不定任务就结束了呢……）
                if (ModLaunch.McLaunchLoader.State == ModBase.LoadState.Loading)
                {
                    ModMain.Hint("请在当前启动任务结束后再试！", ModMain.HintType.Red);
                    return;
                }
                // 生成脚本
                if (ModLaunch.McLaunchStart(new ModLaunch.McLaunchOptions() { SaveBatch = SavePath, Instance = PageInstanceLeft.Instance }))
                {
                    if (Settings.Get<ModLaunch.McLoginType>("LoginType") == ModLaunch.McLoginType.Legacy)
                    {
                        ModMain.Hint("正在导出启动脚本……");
                    }
                    else
                    {
                        ModMain.Hint("正在导出启动脚本……（注意，使用脚本启动可能会导致登录失效！）");
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"导出启动脚本失败（{PageInstanceLeft.Instance.Name}）", LogBehavior.Alert);
            }
        }

        // 补全文件
        private void BtnManageCheck_Click(object sender, EventArgs e)
        {
            try
            {
                if (ModMinecraft.McInstanceLock.IsLocked(PageInstanceLeft.Instance))
                {
                    ModMain.Hint("该版本正在被修改，请稍后再补全文件！", ModMain.HintType.Red);
                    return;
                }
                // 忽略文件检查提示
                if (Conversions.ToBoolean(ModMinecraft.ShouldIgnoreFileCheck(PageInstanceLeft.Instance)))
                {
                    ModMain.Hint("请先关闭 [版本设置 → 设置 → 高级启动选项 → 关闭文件校验]，然后再尝试补全文件！", ModMain.HintType.Blue);
                    return;
                }
                // 重复任务检查
                foreach (var OngoingLoader in ModLoader.LoaderTaskbar)
                {
                    if ((OngoingLoader.Name ?? "") != (PageInstanceLeft.Instance.Name + " 文件补全" ?? ""))
                        continue;
                    ModMain.Hint("正在处理中，请稍候！", ModMain.HintType.Red);
                    return;
                }
                // 启动
                var Loader = new ModLoader.LoaderCombo<string>(PageInstanceLeft.Instance.Name + " 文件补全", ModDownload.DlClientFix(PageInstanceLeft.Instance, true, false));
                // OnStateChanged 的类型是 Action(Of LoaderBase)；VB 原文的空 lambda 携带一个被忽略的 Loader 参数，这里显式写成 Action<LoaderBase>
                Loader.OnStateChanged = new Action<ModLoader.LoaderBase>((_) => { switch (Loader.State) { case ModBase.LoadState.Finished: { ModMain.Hint(Loader.Name + "成功！", ModMain.HintType.Green); break; } case ModBase.LoadState.Failed: { ModMain.Hint(Loader.Name + "失败：" + Loader.Error.GetDisplay(false), ModMain.HintType.Red); break; } case ModBase.LoadState.Canceled: { ModMain.Hint(Loader.Name + "已取消！", ModMain.HintType.Blue); break; } } });
                Loader.Start(PageInstanceLeft.Instance.Name);
                ModLoader.LoaderTaskbarAdd(Loader);
                ModMain.FrmMain.BtnExtraDownload.ShowRefresh();
                ModMain.FrmMain.BtnExtraDownload.Ribble();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"尝试补全文件失败（{PageInstanceLeft.Instance.Name}）", LogBehavior.Alert);
            }
        }

        // 删除版本
        // 修改此代码时，同时修改 PageSelectRight 中的代码
        private void BtnManageDelete_Click(object sender, EventArgs e)
        {
            try
            {
                if (ModMinecraft.McInstanceLock.IsLocked(PageInstanceLeft.Instance))
                {
                    ModMain.Hint("该版本正在被修改，请稍后再删除！", ModMain.HintType.Red);
                    return;
                }
                bool IsShiftPressed = My.Computer.Keyboard.ShiftKeyDown;
                bool IsHintIndie = PageInstanceLeft.Instance.State != ModMinecraft.McInstance.McInstanceState.Error && (PageInstanceLeft.Instance.PathIndie ?? "") != (ModMinecraft.McFolderSelected ?? "");
                var SavesFolder = DirectoryUtils.GetInfo(PageInstanceLeft.Instance.PathIndie + @"saves\");
                var SaveEntries = IsHintIndie && SavesFolder.Exists ? SavesFolder.EnumerateDirectories().OrderByDescending(Save => Save.LastWriteTime).Select(Save => $"{Save.Name}（上次修改：{StringUtils.FormatTimeSpan(Save.LastWriteTime - DateTime.Now, false)}）").ToList() : new List<string>();
                int BackupCount = 0;
                try
                {
                    BackupCount = ModBackup.ListBackups(ModBackup.ContextFromInstance(PageInstanceLeft.Instance)).Count;
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "统计实例备份数量失败，删除提示中将不显示备份信息");
                }
                string BackupHint = BackupCount > 0
                    ? Constants.vbCrLf + $"该实例下的 {BackupCount} 份备份（backups 目录）也将被一并删除，且不会影响其他实例的备份！"
                    : "";
                switch (ModMain.MyMsgBox($"你确定要{(IsShiftPressed ? "永久" : "")}删除版本 {PageInstanceLeft.Instance.Name} 吗？" + (IsHintIndie ? Constants.vbCrLf + "该版本对应的存档、资源包、Mod 等文件也将被一并删除！" + (SaveEntries.Any() ? Constants.vbCrLf + Constants.vbCrLf + "这会删除以下存档：" + Constants.vbCrLf + "· " + SaveEntries.Join(Constants.vbCrLf + "· ") : "") : "") + BackupHint, "版本删除确认", Button2: "取消", IsWarn: IsHintIndie || IsShiftPressed || BackupCount > 0))
                {
                    case 1:
                        {
                            PageInstanceLeft.Instance.ResetSettingsCache();
                            DirectoryUtils.Delete(PageInstanceLeft.Instance.PathVersion, !IsShiftPressed);
                            ModMain.Hint("已删除版本 " + PageInstanceLeft.Instance.Name + "！", ModMain.HintType.Green);
                            break;
                        }
                    case 2:
                        {
                            return;
                        }
                }
                ModLoader.LoaderFolderRun(ModMinecraft.McInstanceListLoader, ModMinecraft.McFolderSelected, ModLoader.LoaderFolderRunType.ForceRun, MaxDepth: 1, ExtraPath: @"versions\");
                ModMain.FrmMain.PageBack();
            }
            catch (OperationCanceledException ex)
            {
                Logger.Warn(ex, $"删除版本 {PageInstanceLeft.Instance.Name} 被主动取消");
            }
            catch (Exception ex)
            {
                Logger.Error(ex, $"删除版本 {PageInstanceLeft.Instance.Name} 失败", LogBehavior.Alert);
            }
        }

        #endregion

    }
}