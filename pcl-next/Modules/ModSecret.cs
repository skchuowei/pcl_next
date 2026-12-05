using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using MeloongCore;
using MeloongCore.Extensions;
using MeloongCore.Wpf.Extensions;
using Newtonsoft.Json.Linq;
using PCLCS;

namespace PCL
{
    // 由于包含加解密等安全信息，本文件中的部分代码已被删除

    internal static class ModSecret
    {

        // 标注 PCL 的不同分支，仅用于替换标记
        public const string VersionBranchMain = "OpenSource";
        // 在开源版的注册表与常规版的注册表隔离，以防数据冲突
        public const string RegFolder = "PCLDebug";
        // 用于微软登录的 ClientId
        public static string OAuthClientId = Environment.GetEnvironmentVariable("PCL_MS_CLIENT_ID") ?? "";
        // CurseForge API Key
        // 取值优先级：环境变量 PCL_CURSEFORGE_API_KEY → 本机注册表（首次使用 CF 源时由 UI 引导申请并写入）。
        // 首次读取会缓存到 _CurseForgeAPIKey；写入新 Key 时由 ResourceSourceGate 同步赋值，避免重启才生效。
        private static string _CurseForgeAPIKey;
        public static string CurseForgeAPIKey
        {
            get
            {
                if (_CurseForgeAPIKey is null)
                    _CurseForgeAPIKey = CurseForgeKeyStore.Resolve() ?? "";
                return _CurseForgeAPIKey;
            }
            set
            {
                _CurseForgeAPIKey = value ?? "";
            }
        }

        #region 网络鉴权

        // MC 下载功能的开关已从编译期常量下移为部署期配置，
        // 改由 ModDownloadPolicy（Modules/Base/ModDownloadPolicy.vb）提供同名只读属性：
        // 优先读环境变量 PCL_ALLOW_MC_DOWNLOAD，其次读启动器目录下的 DownloadPolicy.ini，
        // 均未配置时取内置默认值。
        internal static string SecretCdnSign(string UrlWithMark)
        {
            if (!UrlWithMark.EndsWithF("{CDN}"))
                return UrlWithMark;
            return UrlWithMark.Replace("{CDN}", "").Replace(" ", "%20");
        }
        /// <summary>
    /// 设置 Headers 的 UA、Referer。
    /// </summary>
        internal static void SecretHeadersSign(string Url, ref HttpRequestMessage Req, bool SimulateBrowserHeaders = false)
        {
            if (!Req.Headers.UserAgent.Any())
            {
                if (Url.Contains("baidupcs.com") || Url.Contains("baidu.com"))
                {
                    Req.Headers.Add("User-Agent", "LogStatistic");  // #4951
                }
                else if (SimulateBrowserHeaders)
                {
                    Req.Headers.Add("User-Agent", $"PCL2/{ModBase.VersionBaseName}.{(int)ModBase.BuildType} Mozilla/5.0 AppleWebKit/537.36 Chrome/63.0.3239.132 Safari/537.36");
                }
                else
                {
                    Req.Headers.Add("User-Agent", $"PCL2/{ModBase.VersionBaseName}.{(int)ModBase.BuildType}");
                }
            }
            if (!SimulateBrowserHeaders)
                Req.Headers.Add("Referer", $"http://{ModBase.VersionCode}.open.pcl2.server/");
            // 仅在实际配置了 Key 时附加；空串头会被服务端判为鉴权失败（原实现无条件附加）
            if ((Url.Contains("api.curseforge.com") || Url.Contains("forgecdn.net")) && !string.IsNullOrWhiteSpace(CurseForgeAPIKey))
                Req.Headers.Add("x-api-key", CurseForgeAPIKey);
        }

        #endregion

        #region 主题

        public static ModBase.MyColor Color1 = new ModBase.MyColor(52d, 61d, 74d);
        public static ModBase.MyColor Color2 = new ModBase.MyColor(11d, 91d, 203d);
        public static ModBase.MyColor Color3 = new ModBase.MyColor(19d, 112d, 243d);
        public static ModBase.MyColor Color4 = new ModBase.MyColor(72d, 144d, 245d);
        public static ModBase.MyColor Color5 = new ModBase.MyColor(150d, 192d, 249d);
        public static ModBase.MyColor Color6 = new ModBase.MyColor(213d, 230d, 253d);
        public static ModBase.MyColor Color7 = new ModBase.MyColor(222d, 236d, 253d);
        public static ModBase.MyColor Color8 = new ModBase.MyColor(234d, 242d, 254d);
        public static ModBase.MyColor ColorBg0 = new ModBase.MyColor(150d, 192d, 249d);
        public static ModBase.MyColor ColorBg1 = new ModBase.MyColor(190d, Color7);
        public static ModBase.MyColor ColorGray1 = new ModBase.MyColor(64d, 64d, 64d);
        public static ModBase.MyColor ColorGray2 = new ModBase.MyColor(115d, 115d, 115d);
        public static ModBase.MyColor ColorGray3 = new ModBase.MyColor(140d, 140d, 140d);
        public static ModBase.MyColor ColorGray4 = new ModBase.MyColor(166d, 166d, 166d);
        public static ModBase.MyColor ColorGray5 = new ModBase.MyColor(204d, 204d, 204d);
        public static ModBase.MyColor ColorGray6 = new ModBase.MyColor(235d, 235d, 235d);
        public static ModBase.MyColor ColorGray7 = new ModBase.MyColor(240d, 240d, 240d);
        public static ModBase.MyColor ColorGray8 = new ModBase.MyColor(245d, 245d, 245d);
        public static ModBase.MyColor ColorSemiTransparent = new ModBase.MyColor(1d, Color8);

        public static int ThemeNow = -1;
        public static int ColorHue = 210;
        public static int ColorSat = 85;
        public static int ColorLightAdjust = 0;
        public static OneOf<int, int[]> ColorHueTopbarDelta = 0;
        public static int ThemeDontClick = 0;

        /// <summary>
        /// 深色主题的固定编号。与上游 0~14 号主题号段不冲突，避免后续同步上游主题时撞号。
        /// </summary>
        public const int ThemeDarkId = 100;

        /// <summary>
        /// 主题基线里的卡片画刷（ColorBrushCardGlass 在无背景图时应有的值）。
        /// FormMain.ApplyBackdropTint 在有背景图时会把该资源改写成 tint，移除背景图后用它还原。
        /// </summary>
        public static Brush ThemeCardGlassBrush;

        public static void ThemeRefresh(int NewTheme = -1)
        {
            try
            {
                if (ThemeNow == NewTheme && NewTheme >= 0)
                    return;
                if (NewTheme >= 0)
                    ThemeNow = NewTheme;

                bool IsDark = ThemeNow == ThemeDarkId;
                if (IsDark)
                {
                    // 深色主题改按 PCL2-CE 的 DefaultDark 调色板（OKLCH→sRGB 折算）：
                    // 中性近白文字 + 强调蓝；不再由 HSL 拉出「深蓝灰」，也不再按色相饱和度派生。
                    Color1 = new ModBase.MyColor("#FFE7F3FF");
                    Color2 = new ModBase.MyColor("#FF68B0FF");
                    Color3 = new ModBase.MyColor("#FF2A80E3");
                    Color4 = new ModBase.MyColor("#FF5291DF");
                    Color5 = new ModBase.MyColor("#FF38577E");
                    Color6 = new ModBase.MyColor("#FF18222F");
                    Color7 = new ModBase.MyColor("#FF151C26");
                    Color8 = new ModBase.MyColor("#FF12161D");
                    // CE 的 Bg0 直接等于 Color5（蓝灰），控件描边/滑条都取它
                    ColorBg0 = new ModBase.MyColor("#FF38577E");
                    ColorGray1 = new ModBase.MyColor(242d, 242d, 242d);
                    ColorGray2 = new ModBase.MyColor(174d, 174d, 174d);
                    ColorGray3 = new ModBase.MyColor(128d, 128d, 128d);
                    ColorGray4 = new ModBase.MyColor(143d, 143d, 143d);
                    ColorGray5 = new ModBase.MyColor(85d, 85d, 85d);
                    ColorGray6 = new ModBase.MyColor(34d, 34d, 34d);
                    ColorGray7 = new ModBase.MyColor(28d, 28d, 28d);
                    ColorGray8 = new ModBase.MyColor(22d, 22d, 22d);
                }
                else
                {
                    Color1 = new ModBase.MyColor().FromHSL2(ColorHue, ColorSat * 0.2d, 25d + ColorLightAdjust * 0.3d);
                    Color2 = new ModBase.MyColor().FromHSL2(ColorHue, ColorSat, 45 + ColorLightAdjust);
                    Color3 = new ModBase.MyColor().FromHSL2(ColorHue, ColorSat, 55 + ColorLightAdjust);
                    Color4 = new ModBase.MyColor().FromHSL2(ColorHue, ColorSat, 65 + ColorLightAdjust);
                    Color5 = new ModBase.MyColor().FromHSL2(ColorHue, ColorSat, 80d + ColorLightAdjust * 0.4d);
                    Color6 = new ModBase.MyColor().FromHSL2(ColorHue, ColorSat, 91d + ColorLightAdjust * 0.1d);
                    Color7 = new ModBase.MyColor().FromHSL2(ColorHue, ColorSat, 95d);
                    Color8 = new ModBase.MyColor().FromHSL2(ColorHue, ColorSat, 97d);
                    ColorGray1 = new ModBase.MyColor(64d, 64d, 64d);
                    ColorGray2 = new ModBase.MyColor(115d, 115d, 115d);
                    ColorGray3 = new ModBase.MyColor(140d, 140d, 140d);
                    ColorGray4 = new ModBase.MyColor(166d, 166d, 166d);
                    ColorGray5 = new ModBase.MyColor(204d, 204d, 204d);
                    ColorGray6 = new ModBase.MyColor(235d, 235d, 235d);
                    ColorGray7 = new ModBase.MyColor(240d, 240d, 240d);
                    ColorGray8 = new ModBase.MyColor(245d, 245d, 245d);
                    ColorBg0 = Color4 * 0.4d + Color5 * 0.4d + ColorGray4 * 0.2d;
                }
                ColorBg1 = new ModBase.MyColor(190d, Color7);

                ColorSemiTransparent = new ModBase.MyColor(1d, Color8);
                ModBase.MyColor ColorCard, ColorPopup, ColorTooltip, ColorOverlay, ColorSidebar, ColorSidebarGlass, ColorCardGlass, ColorWindow;
                if (IsDark)
                {
                    // 对齐 CE：页面底是近黑蓝（见 ThemeRefreshMain 的 PanForm），侧栏与卡片是叠在其上的灰面板。
                    // 侧栏比卡片深一档（CE 截图 侧栏 #27282E / 卡片 #2D323A），alpha 同档以保持「左右厚度一致」。
                    ColorCard = new ModBase.MyColor(242d, new ModBase.MyColor("#FF2D323A"));
                    ColorPopup = new ModBase.MyColor("#FF2C3037");
                    ColorTooltip = new ModBase.MyColor("#FF343B45");
                    ColorOverlay = new ModBase.MyColor("#EE0A0D12");
                    ColorSidebar = new ModBase.MyColor(242d, new ModBase.MyColor("#FF27282E"));
                    ColorSidebarGlass = new ModBase.MyColor(230d, new ModBase.MyColor("#FF2A2B32"));
                    ColorCardGlass = new ModBase.MyColor(230d, new ModBase.MyColor("#FF30353E"));
                    ColorWindow = new ModBase.MyColor("#FF161B24");
                }
                else
                {
                    ColorCard = new ModBase.MyColor(245d, 255d, 255d);
                    ColorPopup = new ModBase.MyColor(255d, 255d, 255d);
                    ColorTooltip = new ModBase.MyColor(251d, 251d, 251d);
                    ColorOverlay = new ModBase.MyColor(221d, 221d, 221d);
                    ColorSidebar = new ModBase.MyColor(241d, 255d, 255d);
                    // 与卡片底色上缘同一档，左右两侧共用一套「面板玻璃」厚度
                    ColorSidebarGlass = new ModBase.MyColor(115d, 255d, 255d, 255d);
                    ColorCardGlass = ColorSidebarGlass;
                    ColorWindow = new ModBase.MyColor(245d, 245d, 245d);
                }

                var Res = Application.Current.Resources;
                SetBrush("ColorBrush1", Color1);
                SetBrush("ColorBrush2", Color2);
                SetBrush("ColorBrush3", Color3);
                SetBrush("ColorBrush4", Color4);
                SetBrush("ColorBrush5", Color5);
                SetBrush("ColorBrush6", Color6);
                SetBrush("ColorBrush7", Color7);
                SetBrush("ColorBrush8", Color8);
                SetBrush("ColorBrushBg0", ColorBg0);
                SetBrush("ColorBrushBg1", ColorBg1);
                SetBrush("ColorBrushGray1", ColorGray1);
                SetBrush("ColorBrushGray2", ColorGray2);
                SetBrush("ColorBrushGray3", ColorGray3);
                SetBrush("ColorBrushGray4", ColorGray4);
                SetBrush("ColorBrushGray5", ColorGray5);
                SetBrush("ColorBrushGray6", ColorGray6);
                SetBrush("ColorBrushGray7", ColorGray7);
                SetBrush("ColorBrushGray8", ColorGray8);
                // CE 深色的 HalfWhite 是「33% 不透明的深灰」而不是「33% 白」：
                // 按钮、勾选框、单选框的底色因此比卡片略沉一点，只留描边和文字，不会糊成一块奶白玻璃。
                SetBrush("ColorBrushHalfWhite", IsDark ? Color.FromArgb(85, 43, 43, 46) : Color.FromArgb(85, 255, 255, 255));
                SetBrush("ColorBrushOnAccent", IsDark ? Color.FromArgb(255, 253, 254, 255) : (Color)Color8);
                SetBrush("ColorBrushCard", ColorCard);
                // 深色按 CE：卡片与侧栏同为一层半透明面板、alpha 同档但底色不同（侧栏更深、卡片略亮），
                // 页面底（近黑蓝）从面板边缘透出，形成「抬起的灰面板」层次；亮色两边仍同源同色。
                // 背景图模式下由 FormMain.ApplyBackdropTint 按「磨砂风格」统一改写。
                SetBrush("ColorBrushCardGlass", ColorCardGlass);
                // 供 FormMain.ApplyBackdropTint 在「背景图被移除」时把卡片画刷还原回主题基线（背景图模式下资源会被 tint 覆盖）
                ThemeCardGlassBrush = (Brush)Res["ColorBrushCardGlass"];
                // 卡片 1px 描边：深色取 CE 的 Color5 蓝灰，亮色透明（不改变亮色外观）
                SetBrush("ColorBrushCardBorder", IsDark ? Color.FromArgb(255, 0x38, 0x57, 0x7E) : Colors.Transparent);
                // 卡片标题：深色用 CE 的亮蓝 Color2，亮色维持原主文字色
                SetBrush("ColorBrushCardTitle", IsDark ? (Color)Color2 : (Color)Color1);
                // 输入框底：深色比卡片暗一档（CE 的下拉/输入框在卡片上是下沉的），亮色沿用原半透明白
                SetBrush("ColorBrushInput", IsDark ? Color.FromArgb(255, 0x26, 0x2B, 0x33) : Color.FromArgb(85, 255, 255, 255));
                SetBrush("ColorBrushPopup", ColorPopup);
                SetBrush("ColorBrushTooltip", ColorTooltip);
                SetBrush("ColorBrushOverlay", ColorOverlay);
                SetBrush("ColorBrushSidebar", ColorSidebar);
                SetBrush("ColorBrushSidebarGlass", ColorSidebarGlass);
                SetBrush("ColorBrushWindow", ColorWindow);
                SetBrush("ColorBrushInk", IsDark ? Color.FromArgb(160, 232, 235, 240) : Color.FromArgb(160, 0, 0, 0));
                SetBrush("ColorBrushInkHover", IsDark ? Color.FromArgb(230, 240, 243, 248) : Color.FromArgb(230, 0, 0, 0));
                SetBrush("ColorBrushRedBack", IsDark ? Color.FromArgb(128, 64, 32, 32) : Color.FromArgb(128, 251, 221, 221));
                SetBrush("ColorBrushRedDark", IsDark ? Color.FromArgb(255, 255, 138, 122) : Color.FromArgb(255, 206, 33, 17));
                SetBrush("ColorBrushRedLight", IsDark ? Color.FromArgb(255, 255, 107, 107) : Color.FromArgb(255, 255, 76, 76));
                SetBrush("ColorBrushSemiTransparent", ColorSemiTransparent);
                // 左侧导航栏背景与右侧 MyCard 卡片统一为同一底色（ColorBrushCard），
                // 避免侧栏比卡片偏黄/偏主题色、两侧配色不一致。沿用 PageDownloadInstall 的既有约定。
                SetBrush("ColorBrushBackgroundTransparentSidebar", ColorCard);
                // 按钮边框专用画刷：默认与主题保持一致（Color1 / Color3 / Gray4），供开发者 UI 细调独立覆盖
                SetBrush("ColorBrushButton", Color1);
                SetBrush("ColorBrushButtonHover", Color3);
                SetBrush("ColorBrushButtonPressed", Color3);
                SetBrush("ColorBrushButtonDisabled", ColorGray4);
                Res["ColorObject1"] = (Color)Color1;
                Res["ColorObject2"] = (Color)Color2;
                Res["ColorObject3"] = (Color)Color3;
                Res["ColorObject4"] = (Color)Color4;
                Res["ColorObject5"] = (Color)Color5;
                Res["ColorObject6"] = (Color)Color6;
                Res["ColorObject7"] = (Color)Color7;
                Res["ColorObject8"] = (Color)Color8;
                Res["ColorObjectBg0"] = (Color)ColorBg0;
                Res["ColorObjectBg1"] = (Color)ColorBg1;
                Res["ColorObjectGray1"] = (Color)ColorGray1;
                Res["ColorObjectGray2"] = (Color)ColorGray2;
                Res["ColorObjectGray3"] = (Color)ColorGray3;
                Res["ColorObjectGray4"] = (Color)ColorGray4;
                Res["ColorObjectGray5"] = (Color)ColorGray5;
                Res["ColorObjectGray6"] = (Color)ColorGray6;
                Res["ColorObjectGray7"] = (Color)ColorGray7;
                Res["ColorObjectGray8"] = (Color)ColorGray8;
                Res["ColorObjectShadow"] = IsDark ? Color.FromArgb(255, 0, 0, 0) : (Color)Color1;
                ThemeRefreshMain();
                DevColorApplyOverrides();

                void SetBrush(string Key, Color Value) => Res[Key] = new SolidColorBrush(Value);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "刷新主题颜色失败", LogBehavior.Toast);
            }
        }
        public static void ThemeRefreshMain()
        {
            ModBase.RunInUi(() =>
        {
            if (!ModMain.FrmMain.IsLoaded)
                return;
            bool IsDark = ThemeNow == ThemeDarkId;
            // 顶部条背景：深色直接取强调蓝（对齐 PCL2-CE 深色的蓝色标题栏），亮色沿用原三段渐变
            if (IsDark)
            {
                ModMain.FrmMain.PanTitle.Background = new SolidColorBrush((Color)Color3);
            }
            else
            {
                var TopBrush = new LinearGradientBrush() { EndPoint = new Point(1d, 0d), StartPoint = new Point(0d, 0d) };
                int[] Deltas = ColorHueTopbarDelta.Switch(d => new int[] { -d, 0, d }, d => d);
                TopBrush.GradientStops.Add(new GradientStop() { Offset = 0d, Color = new ModBase.MyColor().FromHSL2(ColorHue + Deltas[0], ColorSat, 48 + ColorLightAdjust) });
                TopBrush.GradientStops.Add(new GradientStop() { Offset = 0.5d, Color = new ModBase.MyColor().FromHSL2(ColorHue + Deltas[1], ColorSat, 54 + ColorLightAdjust) });
                TopBrush.GradientStops.Add(new GradientStop() { Offset = 1d, Color = new ModBase.MyColor().FromHSL2(ColorHue + Deltas[2], ColorSat, 48 + ColorLightAdjust) });
                ModMain.FrmMain.PanTitle.Background = TopBrush;
            }
            ModMain.FrmMain.PanTitle.Background.Freeze();
            // 主页面背景
            if (Settings.Get<bool>("UiBackgroundColorful"))
            {
                var FormBrush = new LinearGradientBrush() { EndPoint = new Point(0.1d, 1d), StartPoint = new Point(0.9d, 0d) };
                double FormLight = IsDark ? 15d : 91d;
                FormBrush.GradientStops.Add(new GradientStop() { Offset = -0.1d, Color = new ModBase.MyColor().FromHSL2(ColorHue - 15, ColorSat * 0.8d, FormLight) });
                FormBrush.GradientStops.Add(new GradientStop() { Offset = 0.4d, Color = new ModBase.MyColor().FromHSL2(ColorHue, ColorSat * 0.8d, FormLight) });
                FormBrush.GradientStops.Add(new GradientStop() { Offset = 1.1d, Color = new ModBase.MyColor().FromHSL2(ColorHue + 15, ColorSat * 0.8d, FormLight) });
                ModMain.FrmMain.PanForm.Background = FormBrush;
            }
            else
            {
                ModMain.FrmMain.PanForm.Background = IsDark
                    ? (ModBase.MyColor)new ModBase.MyColor("#FF161B24")
                    : new ModBase.MyColor(245d, 245d, 245d);
            }
            ModMain.FrmMain.PanForm.Background.Freeze();
        });
        }

        // —— 开发者测试：UI 细调覆盖层 ——
        // 在 ThemeRefresh 算出的主题基线之上，叠加开发者在「UI 设置（测试）」中写入的覆盖色。
        // 仅当对应设置非空时才覆盖；清空（恢复默认）时自动回落到主题基线，不污染正式配色。
        public static void DevColorApplyOverrides()
        {
            try
            {
                var Res = Application.Current.Resources;
                // ColorBrushScrollBar 不随 ThemeRefresh 重算，不纳入覆盖，否则清空后无法回落。
                ApplyDevBrush(Res, "UiDevColorAccent", "ColorBrush3", "ColorBrush4", "ColorBrushOnAccent");
                ApplyDevBrush(Res, "UiDevColorText", "ColorBrush1");
                ApplyDevBrush(Res, "UiDevColorBtnDefault", "ColorBrushButton");
                ApplyDevBrush(Res, "UiDevColorBtnHover", "ColorBrushButtonHover");
                ApplyDevBrush(Res, "UiDevColorBtnPressed", "ColorBrushButtonPressed");
                ApplyDevBrush(Res, "UiDevColorBtnDisabled", "ColorBrushButtonDisabled");
                ApplyDevBrush(Res, "UiDevColorPopup", "ColorBrushPopup");
                // 主窗体背景与标题栏：与 ThemeRefreshMain 一致在 UI 队列中执行，保证排在主题基线之后。
                // 清空覆盖时 ThemeRefreshMain 会自行恢复基线，故此处无需额外回滚。
                string Bg = Settings.Get<string>("UiDevColorBg");
                string Ac = Settings.Get<string>("UiDevColorAccent");
                if (!string.IsNullOrEmpty(Bg) || !string.IsNullOrEmpty(Ac))
                    ModBase.RunInUi(() =>
                    {
                        if (ModMain.FrmMain is null || !ModMain.FrmMain.IsLoaded)
                            return;
                        if (!string.IsNullOrEmpty(Bg))
                            ModMain.FrmMain.PanForm.Background = new SolidColorBrush((Color)new ModBase.MyColor(Bg));
                        if (!string.IsNullOrEmpty(Ac))
                            DevApplyTitleBar(new ModBase.MyColor(Ac));
                    });
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "应用开发者配色覆盖失败");
            }
        }

        private static void ApplyDevBrush(System.Windows.ResourceDictionary Res, string SettingKey, params string[] BrushKeys)
        {
            string Hex = Settings.Get<string>(SettingKey);
            if (string.IsNullOrEmpty(Hex))
                return;
            var Brush = new SolidColorBrush((Color)new ModBase.MyColor(Hex));
            foreach (var Key in BrushKeys)
                Res[Key] = Brush;
        }

        // 用开发者指定的主题色重算标题栏三段渐变（沿用 ThemeRefreshMain 的三段结构，明暗随主题色轻微浮动）
        private static void DevApplyTitleBar(ModBase.MyColor Accent)
        {
            ModBase.RunInUi(() =>
            {
                if (ModMain.FrmMain is null || !ModMain.FrmMain.IsLoaded)
                    return;
                var Brush = new LinearGradientBrush() { EndPoint = new Point(1d, 0d), StartPoint = new Point(0d, 0d) };
                Brush.GradientStops.Add(new GradientStop() { Offset = 0d, Color = (Color)(Accent * 0.9d) });
                Brush.GradientStops.Add(new GradientStop() { Offset = 0.5d, Color = (Color)Accent });
                Brush.GradientStops.Add(new GradientStop() { Offset = 1d, Color = (Color)(Accent * 1.1d) });
                ModMain.FrmMain.PanTitle.Background = Brush;
                ModMain.FrmMain.PanTitle.Background.Freeze();
            });
        }
        internal static void ThemeCheckAll(bool EffectSetup)
        {
        }
        internal static bool ThemeCheckOne(int Id)
        {
            return true;
        }
        internal static bool ThemeUnlock(int Id, bool ShowDoubleHint = true, string UnlockHint = null)
        {
            return false;
        }

        #endregion

        #region 更新

        // 检查更新走 ModUpdate（GitHub Releases API → 下载 → 重启安装）。
        // 若用户把「启动器更新」设为关闭（SystemSystemUpdate == 3），RunInteractiveCheck 会直接返回；
        // 这种情况下再引导用户手动前往 Releases，避免出现"点了检查更新却什么都没发生"。
        internal static void UpdateCheckByButton()
        {
            if (Settings.Get<int>("SystemSystemUpdate") == 3)
            {
                ModBase.OpenWebsite("https://github.com/skchuowei/pcl_next/releases");
                return;
            }
            ModUpdate.RunInteractiveCheck(Silent: false);
        }

        #endregion

        #region 联网配置

        // 上游遗留字段：开源版的配置获取流程已被移除（见 PageLinkMain 中「开源版无法联网获取配置」），
        // 全仓库无任何赋值点，运行期恒为 null；保留以维持上游 API 与后续恢复余地，故豁免 CS0649
#pragma warning disable CS0649
        /// <summary>
    /// 联网获取的配置信息。
    /// 若获取失败或仍在获取中，可能为 Nothing。
    /// </summary>
        public static JObject ServerConfig;
#pragma warning restore CS0649

        public static ModLoader.LoaderTask<int, int> ServerLoader = new ModLoader.LoaderTask<int, int>("PCL Next 配置更新", (_) => Logger.Info("该版本中不包含更新通知功能……"), Priority: ThreadPriority.BelowNormal) { ReloadTimeout = 1000 * 60 * 60 }; // 超时 1 小时

        #endregion

        #region 赞助等级

        public static DonationRank CurrentRank
        {
            get
            {
                return DonationRank.None;
            }
        }

        public static void InputPotatoCode(bool IsUpdating)
        {
        }
        internal static void GeneratePotatoCode()
        {
        }

        /// <summary>
    /// 获取设备识别码。
    /// </summary>
        internal static string GetIdentify()
        {
            return "0000-0000-0000-0000";
        }

        #endregion

    }
}