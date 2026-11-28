using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using MeloongCore;

namespace PCL
{
    /// <summary>
    /// 扩展市场页。布局与「下载 → Mod」页一致（搜索卡 + 条目列表 + 加载卡），
    /// 条目控件复用资源列表的 64 高样式；详情另开副页面（见 PageDownloadExtDetail）。
    ///
    /// 数据只有两个来源：官方索引仓（默认，零 API 调用）与 GitHub Topic 兜底（只读，不可安装）。
    /// </summary>
    public partial class PageDownloadExt
    {
        private ExtMarketResult _result;
        private bool _loadedOnce;
        private bool _loading;

        public PageDownloadExt()
        {
            InitializeComponent();
            PageEnter += OnPageEnter;
            TextSearchName.TextChanged += (_, _) => Render();
            ComboSearchLevel.SelectionChanged += (_, _) => Render();
        }

        private void OnPageEnter()
        {
            // 懒加载：只有真正进到这一页才发请求，避免启动时占网络
            if (!_loadedOnce) Reload();
        }

        #region 按钮

        private void BtnSearchRun_Click(object sender, MouseButtonEventArgs e)
        {
            Reload();
        }

        private void BtnSearchTopic_Click(object sender, MouseButtonEventArgs e)
        {
            Reload(topicOnly: true);
        }

        private void BtnOpenExt_Click(object sender, MouseButtonEventArgs e)
        {
            if (ModMain.FrmMain is null) return;
            ModMain.FrmMain.PageChange(new FormMain.PageStackData { Page = FormMain.PageType.Setup },
                FormMain.PageSubType.SetupExt);
        }

        #endregion

        #region 加载

        /// <summary>供左侧导航的「刷新」按钮调用。</summary>
        public void ReloadFromOutside()
        {
            _loadedOnce = true;
            Reload();
        }

        private void Reload(bool topicOnly = false)
        {
            if (_loading) return;
            _loading = true;
            _loadedOnce = true;
            SetLoading(true);
            LabStatus.Text = topicOnly ? "正在按主题检索…" : "正在读取索引…";

            ModBase.RunInNewThread(() =>
            {
                ExtMarketResult result;
                try
                {
                    if (topicOnly)
                    {
                        result = new ExtMarketResult();
                        ExtMarket.DiscoverTopic(result);
                        result.SourceLabel = "GitHub 主题";
                    }
                    else
                    {
                        ModGitHub.ClearCache();
                        result = ExtMarket.Load();
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error(ex, "[ExtMarket] 市场加载失败");
                    result = new ExtMarketResult();
                    result.Errors.Add("读取扩展市场失败：" + ex.Message);
                }

                ModBase.RunInUi(() => Apply(result));
            }, "ExtMarket Load");
        }

        private void Apply(ExtMarketResult result)
        {
            _loading = false;
            _result = result;
            SetLoading(false);

            int validCount = result.Entries.Count(entry => entry.IsValid);
            string label = string.IsNullOrEmpty(result.SourceLabel) ? "未加载" : result.SourceLabel;
            LabStatus.Text = $"{label} · {validCount} 个扩展" + (result.Stale ? " · 缓存" : "");

            bool stale = result.Stale;
            HintStale.Visibility = stale ? Visibility.Visible : Visibility.Collapsed;
            if (stale)
                HintStale.Text = "当前显示的是本地缓存（网络暂时不可用），内容可能已过期。点「刷新索引」重试。";

            bool limited = result.RateLimited;
            HintRate.Visibility = limited ? Visibility.Visible : Visibility.Collapsed;
            if (limited)
                HintRate.Text = result.RateLimitReset is null
                    ? "GitHub 已限流，请稍后再试。"
                    : $"GitHub 已限流，额度将在 {result.RateLimitReset.Value.LocalDateTime:HH:mm} 恢复。";

            if (result.Errors.Count > 0 && !stale && !limited)
            {
                HintRate.Visibility = Visibility.Visible;
                HintRate.Text = string.Join("\n", result.Errors.Take(3));
            }

            Render();
        }

        private void SetLoading(bool loading)
        {
            PanLoad.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
            PanContent.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
        }

        #endregion

        #region 渲染

        private void Render()
        {
            PanList.Children.Clear();
            if (_result is null) return;

            string keyword = (TextSearchName.Text ?? "").Trim().ToLowerInvariant();
            int levelIndex = ComboSearchLevel.SelectedIndex;

            var shown = _result.Entries
                .Where(entry => entry.IsValid)
                .Where(entry => levelIndex switch
                {
                    1 => !entry.IsCodeLevel,
                    2 => entry.IsCodeLevel,
                    _ => true
                })
                .Where(entry => keyword.Length == 0 || Matches(entry, keyword))
                .OrderByDescending(entry => entry.UpdatedAt)
                .ToList();

            foreach (var entry in shown)
            {
                var item = new MyVirtualizingElement<MyExtMarketItem>(() =>
                {
                    var control = new MyExtMarketItem();
                    control.Bind(entry);
                    control.Click += Item_Click;
                    return control;
                })
                { Height = 64d };
                PanList.Children.Add(item);
            }

            bool empty = shown.Count == 0;
            LabEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            if (empty)
            {
                LabEmpty.Text = _result.Entries.Any(entry => entry.IsValid)
                    ? "没有符合条件的扩展，试试清空搜索框或切换等级。"
                    : "市场里还没有扩展。\n作者把仓库打上 pclnext-plugin 主题并发一个 .pclnx Release 后，下一小时的索引刷新就会收录。";
            }
        }

        private static bool Matches(ExtMarketEntry entry, string keyword)
        {
            string haystack = string.Join(" ", entry.Name, entry.Id, entry.Description, entry.DisplayAuthor).ToLowerInvariant();
            return haystack.Contains(keyword);
        }

        private void Item_Click(object sender, MouseButtonEventArgs e)
        {
            if (sender is not MyExtMarketItem item || item.Entry is null) return;
            if (ModMain.FrmMain is null) return;
            e.Handled = true;
            ModMain.FrmMain.PageChange(new FormMain.PageStackData
            {
                Page = FormMain.PageType.ExtDetail,
                Additional = new object[] { item.Entry }
            });
        }

        #endregion
    }
}
