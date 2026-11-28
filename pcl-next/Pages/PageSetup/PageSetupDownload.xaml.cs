using System;
using System.Windows;
using MeloongCore;
using Microsoft.VisualBasic;
using Microsoft.VisualBasic.CompilerServices;

namespace PCL
{
    public partial class PageSetupDownload
    {

        private bool _PageSetupDownload_Loaded_IsLoaded = false;

        public PageSetupDownload()
        {
            InitializeComponent();
            this.SliderDownloadThread.PreviewChange += (p1, p2) => SliderDownloadThread_PreviewChange((object)p1, (ModBase.RouteEventArgs)p2);
            this.BtnCurseForgeKey.Click += (p1, p2) => BtnCurseForgeKey_Click();
            this.BtnCurseForgeKeyClear.Click += (p1, p2) => BtnCurseForgeKeyClear_Click();
            this.Loaded += PageSetupDownload_Loaded;
        }

        private void PageSetupDownload_Loaded(object sender, RoutedEventArgs e)
        {
            this.PanBack.ScrollToHome();
            if (_PageSetupDownload_Loaded_IsLoaded)
                return;
            _PageSetupDownload_Loaded_IsLoaded = true;

            ModAnimation.AniControlEnabled += 1;
            Refresh();
            SliderLoad();
            ModAnimation.AniControlEnabled -= 1;
        }

        public void Refresh()
        {
            try
            {
                SettingService.RefreshSettings(this);
                RefreshCurseForgeKeyState();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "重载下载设置时出错");
            }
        }

        // CurseForge API Key：配置后写入本机注册表，后续启动自动读取，无需再设环境变量
        private void BtnCurseForgeKey_Click()
        {
            try
            {
                if (ResourceSourceGate.EnsureCurseForgeKey(ForcePrompt: true))
                    ModMain.Hint("CurseForge API Key 已保存并立即生效", ModMain.HintType.Green);
                else
                    ModMain.Hint("未配置 CurseForge API Key，资源页将继续使用 Modrinth 源", ModMain.HintType.Blue);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "配置 CurseForge API Key 失败", LogBehavior.Toast);
            }
            RefreshCurseForgeKeyState();
        }

        private void BtnCurseForgeKeyClear_Click()
        {
            try
            {
                ResourceSourceGate.ClearCurseForgeKey();
                ModMain.Hint("已清除本机保存的 CurseForge API Key", ModMain.HintType.Blue, false);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "清除 CurseForge API Key 失败", LogBehavior.Toast);
            }
            RefreshCurseForgeKeyState();
        }

        private void RefreshCurseForgeKeyState()
        {
            try
            {
                bool Available = ResourceSourceGate.CurseForgeAvailable;
                bool StoredLocally = RegistryUtils.Has(CurseForgeKeyStore.RegistryFolder, CurseForgeKeyStore.RegistryEntry);
                this.LabCurseForgeKey.Text = Available
                    ? (StoredLocally ? "已配置（来自本机注册表）" : "已配置（来自环境变量）")
                    : "未配置：首次使用 CurseForge 源时会自动引导";
                this.BtnCurseForgeKey.Text = Available ? "更换密钥" : "配置密钥";
                this.BtnCurseForgeKeyClear.Visibility = StoredLocally ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "刷新 CurseForge 密钥状态失败");
            }
        }

        public void Reset()
        {
            try
            {
                SettingService.ResetSettings(this);
                Logger.Info("已初始化下载设置");
                ModMain.Hint("已初始化下载设置！", ModMain.HintType.Green, false);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "初始化下载设置失败", LogBehavior.Alert);
            }
            Refresh();
        }

        // 滑动条
        private void SliderLoad()
        {
            this.SliderDownloadThread.GetHintText = new Func<object, object>(v => Operators.AddObject(v, 1));
            this.SliderDownloadSpeed.GetHintText = new Func<object, object>(v => { switch (v) { case var @case when Operators.ConditionalCompareObjectLessEqual(@case, 14, false): { return Operators.ConcatenateObject(Operators.MultiplyObject(Operators.AddObject(v, 1), 0.1d), " M/s"); } case var case1 when Operators.ConditionalCompareObjectLessEqual(case1, 31, false): { return Operators.ConcatenateObject(Operators.MultiplyObject(Operators.SubtractObject(v, 11), 0.5d), " M/s"); } case var case2 when Operators.ConditionalCompareObjectLessEqual(case2, 41, false): { return Operators.ConcatenateObject(Operators.SubtractObject(v, 21), " M/s"); } default: { return "无限制"; } } });
            // 新增的并发档位：0 统一表示「不限制 / 不主动追加」，与引擎语义一致
            this.SliderDownloadChunkPerHost.GetHintText = new Func<object, object>(v => ChunkHint(v));
            this.SliderDownloadChunkPerHostRelaxed.GetHintText = new Func<object, object>(v => ChunkHint(v));
            this.SliderDownloadChunkPerFile.GetHintText = new Func<object, object>(v => ChunkHint(v));
            this.SliderDownloadSpeedLow.GetHintText = new Func<object, object>(v => SpeedLowHint(v));
            this.SliderDownloadMultiSourceMax.GetHintText = new Func<object, object>(v => SourceCountHint(v));
        }

        /// <summary>多源参与上限的提示文案：0 = 不限制，其余按源数显示。</summary>
        private static object SourceCountHint(object Value)
        {
            var Count = Conversions.ToInteger(Value);
            return Count <= 0 ? (object)"不限制" : Count + " 个源";
        }

        /// <summary>并发档位的提示文案：0 = 不限制，其余按条数显示。</summary>
        private static object ChunkHint(object Value)
        {
            var Count = Conversions.ToInteger(Value);
            return Count <= 0 ? (object)"不限制" : Count + " 条连接";
        }

        /// <summary>追加阈值档位的提示文案：每档 128 KB/s，0 = 不主动追加。</summary>
        private static object SpeedLowHint(object Value)
        {
            var Level = Conversions.ToInteger(Value);
            if (Level <= 0)
                return "不主动追加";
            return Math.Round(Level * 0.125d, 2).ToString("0.##") + " MB/s";
        }
        private void SliderDownloadThread_PreviewChange(object sender, ModBase.RouteEventArgs e)
        {
            if (this.SliderDownloadThread.Value < 100)
                return;
            if (!Settings.Get<bool>("HintDownloadThread"))
            {
                Settings.Set("HintDownloadThread", true);
                ModMain.MyMsgBox("如果设置过多的下载线程，可能会导致下载时出现非常严重的卡顿。" + Constants.vbCrLf + "一般设置 64 线程即可满足大多数下载需求，除非你知道你在干什么，否则不建议设置更多的线程数！", "警告", "我知道了", IsWarn: true);
            }
        }

    }
}
