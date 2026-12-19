using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using MeloongCore;

namespace PCL
{
    /// <summary>
    /// 扩展市场的列表条目。外观与 <see cref="MyResourceItem"/> 完全一致（复用同一套 64 高布局与
    /// 版本/下载/时间/来源四个信息位），区别只在于点击后打开的是扩展详情，而不是 MC 资源详情。
    /// </summary>
    internal partial class MyExtMarketItem
    {
        public int Uuid = ModBase.GetUuid();

        /// <summary>本条目对应的市场数据。由页面在 <see cref="Bind"/> 时写入。</summary>
        public ExtMarketEntry Entry;

        #region 文本

        public string Title
        {
            get => LabTitle.Text;
            set
            {
                if (LabTitle.Text == value) return;
                LabTitle.Text = value;
            }
        }

        public string SubTitle
        {
            get => LabTitleRaw?.Text ?? "";
            set
            {
                if (LabTitleRaw.Text == value) return;
                LabTitleRaw.Text = value;
                LabTitleRaw.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;
            }
        }

        public string Description
        {
            get => LabInfo.Text;
            set
            {
                if (LabInfo.Text == value) return;
                LabInfo.Text = value;
            }
        }

        public string VersionText
        {
            set => LabVersion.Text = value;
        }

        public string DownloadText
        {
            set => LabDownload.Text = value;
        }

        public string TimeText
        {
            set => LabTime.Text = value;
        }

        public string SourceText
        {
            set => LabSource.Text = value;
        }

        public List<string> Tags
        {
            set
            {
                PanTags.Children.Clear();
                var tags = value ?? new List<string>();
                PanTags.Visibility = tags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                foreach (string text in tags)
                {
                    var border = new Border
                    {
                        Background = new ModBase.MyColor("#11000000"),
                        Padding = new Thickness(3d, 1d, 3d, 1d),
                        CornerRadius = new CornerRadius(3d),
                        Margin = new Thickness(0d, 0d, 3d, 0d),
                        SnapsToDevicePixels = true,
                        UseLayoutRounding = false
                    };
                    border.Child = new System.Windows.Controls.TextBlock
                    {
                        Text = text,
                        Foreground = new ModBase.MyColor("#868686"),
                        FontSize = 11d
                    };
                    PanTags.Children.Add(border);
                }
            }
        }

        #endregion

        /// <summary>把一条市场数据灌进界面。</summary>
        public void Bind(ExtMarketEntry entry)
        {
            Entry = entry;
            Title = entry.Name;
            SubTitle = " · " + entry.DisplayAuthor;
            Description = entry.Description;
            VersionText = entry.IsOfficialBundle
                ? "自动选择"
                : string.IsNullOrEmpty(entry.Version) ? "—" : entry.Version;
            DownloadText = entry.Downloads > 0 ? FormatCount(entry.Downloads) : "—";
            TimeText = FormatTime(entry.UpdatedAt);
            // 索引条目带完整包地址与 sha256，可直接安装；Topic 兜底条目只读
            SourceText = entry.Source == "topic"
                ? "主题（只读）"
                : entry.IsOfficial ? "官方" : "索引";
            Tags = entry.Tags;
        }

        private static string FormatCount(long count)
        {
            if (count >= 10000) return (count / 10000d).ToString("0.#") + "w";
            if (count >= 1000) return (count / 1000d).ToString("0.#") + "k";
            return count.ToString();
        }

        private static string FormatTime(string updatedAt)
        {
            if (string.IsNullOrEmpty(updatedAt)) return "—";
            // GitHub 返回 ISO8601（2026-11-15T11:41:09Z），列表只显示到日期
            return updatedAt.Length >= 10 ? updatedAt.Substring(0, 10) : updatedAt;
        }

        #region 点击与悬停

        public event ClickEventHandler Click;

        public delegate void ClickEventHandler(object sender, MouseButtonEventArgs e);

        private bool _isMouseDown;

        public MyExtMarketItem()
        {
            InitializeComponent();
            LabInfo.MouseEnter += (_, _) =>
            {
                ToolTipInfo.Content = LabInfo.Text;
                LabInfo.ToolTip = ModBase.IsTextTrimmed(LabInfo) ? ToolTipInfo : null;
            };
            PreviewMouseLeftButtonDown += (_, _) => { if (IsMouseOver) _isMouseDown = true; };
            PreviewMouseLeftButtonUp += (_, e) =>
            {
                bool wasDown = _isMouseDown;
                _isMouseDown = false;
                if (wasDown) Click?.Invoke(this, e);
            };
            MouseEnter += RefreshColor;
            MouseLeave += RefreshColor;
        }

        private Border _rectBack;

        private Border RectBack
        {
            get
            {
                if (_rectBack is null)
                {
                    var rect = new Border
                    {
                        Name = "RectBack",
                        CornerRadius = new CornerRadius(3d),
                        BorderThickness = new Thickness(ModBase.GetWPFSize(1d)),
                        SnapsToDevicePixels = true,
                        IsHitTestVisible = false,
                        Opacity = 0d
                    };
                    rect.SetResourceReference(Border.BackgroundProperty, "ColorBrush7");
                    rect.SetResourceReference(Border.BorderBrushProperty, "ColorBrush6");
                    Grid.SetColumnSpan(rect, 999);
                    Grid.SetRowSpan(rect, 999);
                    Children.Insert(0, rect);
                    _rectBack = rect;
                }
                return _rectBack;
            }
        }

        private void RefreshColor(object sender, EventArgs e)
        {
            bool over = IsMouseOver;
            if (over)
            {
                RectBack.Opacity = 1d;
                RectBack.SetResourceReference(Border.BackgroundProperty, "ColorBrushBg1");
            }
            else
            {
                RectBack.Opacity = 0d;
            }
        }

        #endregion
    }
}
