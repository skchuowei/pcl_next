using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Shapes;

namespace PCL
{
    /// <summary>
    /// 轻量 lucide 风格描边图标：仅承载 24×24 网格下的 path / circle / rect 元素定义。
    /// 渲染由 <see cref="MyListItem"/> 按描边线稿方式绘制（圆头端点、圆角连接）。
    /// </summary>
    public static class LucideIcon
    {
        public enum Kind { Path, Circle, Rect }

        public sealed class Element
        {
            public Kind Kind;
            /// <summary>Path 的几何路径 d。</summary>
            public string Data;
            public double Cx, Cy, R;
            public double X, Y, Width, Height, Radius;
            /// <summary>Circle 是否为实心填充（lucide 内色点）；否则为描边空心。</summary>
            public bool Filled;
        }

        /// <summary>
        /// 名称 → 元素列表。坐标统一为 24×24 网格，与 lucide 官方 SVG 一致。
        /// </summary>
        public static readonly Dictionary<string, List<Element>> Icons = new Dictionary<string, List<Element>>
        {
            ["play"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M5 5a2 2 0 0 1 3.008-1.728l11.997 6.998a2 2 0 0 1 .003 3.458l-12 7A2 2 0 0 1 5 19z" }
            },
            ["file-text"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M6 22a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h8a2.4 2.4 0 0 1 1.704.706l3.588 3.588A2.4 2.4 0 0 1 20 8v12a2 2 0 0 1-2 2z" },
                new Element { Kind = Kind.Path, Data = "M14 2v5a1 1 0 0 0 1 1h5" },
                new Element { Kind = Kind.Path, Data = "M10 9H8" },
                new Element { Kind = Kind.Path, Data = "M16 13H8" },
                new Element { Kind = Kind.Path, Data = "M16 17H8" }
            },
            ["arrow-left"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "m12 19-7-7 7-7" },
                new Element { Kind = Kind.Path, Data = "M19 12H5" }
            },
            ["server"] = new List<Element>
            {
                new Element { Kind = Kind.Rect, X = 2, Y = 2, Width = 20, Height = 8, Radius = 2 },
                new Element { Kind = Kind.Rect, X = 2, Y = 14, Width = 20, Height = 8, Radius = 2 },
                new Element { Kind = Kind.Path, Data = "M6 6h.01" },
                new Element { Kind = Kind.Path, Data = "M6 18h.01" }
            },
            ["bubbles"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M7.001 15.085A1.5 1.5 0 0 1 9 16.5" },
                new Element { Kind = Kind.Circle, Cx = 18.5, Cy = 8.5, R = 3.5 },
                new Element { Kind = Kind.Circle, Cx = 7.5, Cy = 16.5, R = 5.5 },
                new Element { Kind = Kind.Circle, Cx = 7.5, Cy = 4.5, R = 2.5 }
            },
            ["palette"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M12 22a1 1 0 0 1 0-20 10 9 0 0 1 10 9 5 5 0 0 1-5 5h-2.25a1.75 1.75 0 0 0-1.4 2.8l.3.4a1.75 1.75 0 0 1-1.4 2.8z" },
                new Element { Kind = Kind.Circle, Cx = 13.5, Cy = 6.5, R = 0.5, Filled = true },
                new Element { Kind = Kind.Circle, Cx = 17.5, Cy = 10.5, R = 0.5, Filled = true },
                new Element { Kind = Kind.Circle, Cx = 6.5, Cy = 12.5, R = 0.5, Filled = true },
                new Element { Kind = Kind.Circle, Cx = 8.5, Cy = 7.5, R = 0.5, Filled = true }
            },
            ["image"] = new List<Element>
            {
                new Element { Kind = Kind.Rect, X = 3, Y = 3, Width = 18, Height = 18, Radius = 2 },
                new Element { Kind = Kind.Circle, Cx = 9, Cy = 9, R = 2 },
                new Element { Kind = Kind.Path, Data = "m21 15-3.086-3.086a2 2 0 0 0-2.828 0L6 21" }
            },
            ["layout-dashboard"] = new List<Element>
            {
                new Element { Kind = Kind.Rect, X = 3, Y = 3, Width = 7, Height = 9, Radius = 1 },
                new Element { Kind = Kind.Rect, X = 14, Y = 3, Width = 7, Height = 5, Radius = 1 },
                new Element { Kind = Kind.Rect, X = 14, Y = 12, Width = 7, Height = 9, Radius = 1 },
                new Element { Kind = Kind.Rect, X = 3, Y = 16, Width = 7, Height = 5, Radius = 1 }
            },
            ["download"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M12 15V3" },
                new Element { Kind = Kind.Path, Data = "M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4" },
                new Element { Kind = Kind.Path, Data = "m7 10 5 5 5-5" }
            },
            ["message-circle"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M2.992 16.342a2 2 0 0 1 .094 1.167l-1.065 3.29a1 1 0 0 0 1.236 1.168l3.413-.998a2 2 0 0 1 1.099.092 10 10 0 1 0-4.777-4.719" }
            },
            ["user"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M19 21v-2a4 4 0 0 0-4-4H9a4 4 0 0 0-4 4v2" },
                new Element { Kind = Kind.Circle, Cx = 12, Cy = 7, R = 4 }
            },
            ["flask-conical"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M14 2v6a2 2 0 0 0 .245.96l5.51 10.08A2 2 0 0 1 18 22H6a2 2 0 0 1-1.755-2.96l5.51-10.08A2 2 0 0 0 10 8V2" },
                new Element { Kind = Kind.Path, Data = "M6.453 15h11.094" },
                new Element { Kind = Kind.Path, Data = "M8.5 2h7" }
            },
            ["grid-2x2"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M12 3v18" },
                new Element { Kind = Kind.Path, Data = "M3 12h18" },
                new Element { Kind = Kind.Rect, X = 3, Y = 3, Width = 18, Height = 18, Radius = 2 }
            },
            // lucide: sliders —— 三联滑杆，用于「设置」类导航项
            ["sliders"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M4 21v-7" },
                new Element { Kind = Kind.Path, Data = "M4 10V3" },
                new Element { Kind = Kind.Path, Data = "M12 21v-9" },
                new Element { Kind = Kind.Path, Data = "M12 8V3" },
                new Element { Kind = Kind.Path, Data = "M20 21v-5" },
                new Element { Kind = Kind.Path, Data = "M20 12V3" },
                new Element { Kind = Kind.Path, Data = "M2 14h4" },
                new Element { Kind = Kind.Path, Data = "M10 8h4" },
                new Element { Kind = Kind.Path, Data = "M18 16h4" }
            },
            // 联机大厅：连接状态 / 延迟 / 邀请码 / 身份 / 时长
            ["globe"] = new List<Element>
            {
                new Element { Kind = Kind.Circle, Cx = 12, Cy = 12, R = 10 },
                new Element { Kind = Kind.Path, Data = "M2 12h20" },
                new Element { Kind = Kind.Path, Data = "M12 2a15.3 15.3 0 0 1 4 10 15.3 15.3 0 0 1-4 10 15.3 15.3 0 0 1-4-10 15.3 15.3 0 0 1 4-10z" }
            },
            ["gauge"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M12 14l4-4" },
                new Element { Kind = Kind.Path, Data = "M3.34 19a10 10 0 1 1 17.32 0" }
            },
            ["send"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M22 2L11 13" },
                new Element { Kind = Kind.Path, Data = "M22 2l-7 20-4-9-9-4z" }
            },
            ["arrow-up-down"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "m21 16-4 4-4-4" },
                new Element { Kind = Kind.Path, Data = "M17 20V4" },
                new Element { Kind = Kind.Path, Data = "m3 8 4-4 4 4" },
                new Element { Kind = Kind.Path, Data = "M7 4v16" }
            },
            ["clock"] = new List<Element>
            {
                new Element { Kind = Kind.Circle, Cx = 12, Cy = 12, R = 10 },
                new Element { Kind = Kind.Path, Data = "M12 6v6l4 2" }
            },
            ["copy"] = new List<Element>
            {
                new Element { Kind = Kind.Rect, X = 8, Y = 8, Width = 14, Height = 14, Radius = 2 },
                new Element { Kind = Kind.Path, Data = "M4 16c-1.1 0-2-.9-2-2V4c0-1.1.9-2 2-2h10c1.1 0 2 .9 2 2" }
            },
            ["power"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M12 2v10" },
                new Element { Kind = Kind.Path, Data = "M18.36 6.64a9 9 0 1 1-12.73 0" }
            },
            // lucide: bell —— 通知铃铛，用于「通知与更新」
            ["bell"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M10.268 21a2 2 0 0 0 3.464 0" },
                new Element { Kind = Kind.Path, Data = "M3.262 15.326A1 1 0 0 0 4 17h16a1 1 0 0 0 .74-1.673C19.41 13.956 18 12.499 18 8A6 6 0 0 0 6 8c0 4.499-1.411 5.956-2.738 7.326" }
            },
            // lucide: puzzle —— 拼图，用于「扩展」
            ["puzzle"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M15.39 4.39a1 1 0 0 0 1.68-.474 2.5 2.5 0 1 1 3.014 3.015 1 1 0 0 0-.474 1.68l1.683 1.682a2.414 2.414 0 0 1 0 3.414L19.61 15.39a1 1 0 0 1-1.68-.474 2.5 2.5 0 1 0-3.014 3.015 1 1 0 0 1 .474 1.68l-1.683 1.682a2.414 2.414 0 0 1-3.414 0L8.61 19.61a1 1 0 0 0-1.68.474 2.5 2.5 0 1 1-3.014-3.015 1 1 0 0 0 .474-1.68l-1.683-1.682a2.414 2.414 0 0 1 0-3.414L4.39 8.61a1 1 0 0 1 1.68.474 2.5 2.5 0 1 0 3.014-3.015 1 1 0 0 1-.474-1.68l1.683-1.682a2.414 2.414 0 0 1 3.414 0z" }
            },
            // lucide: users —— 多人，用于联机大厅
            ["users"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2" },
                new Element { Kind = Kind.Path, Data = "M16 3.128a4 4 0 0 1 0 7.744" },
                new Element { Kind = Kind.Path, Data = "M22 21v-2a4 4 0 0 0-3-3.87" },
                new Element { Kind = Kind.Circle, Cx = 9, Cy = 7, R = 4 }
            },
            // lucide: contrast —— 对半圆，用于「外观」
            ["contrast"] = new List<Element>
            {
                new Element { Kind = Kind.Circle, Cx = 12, Cy = 12, R = 10 },
                new Element { Kind = Kind.Path, Data = "M12 18a6 6 0 0 0 0-12v12z" }
            },
            // lucide: layers —— 层叠，用于「背景与音乐」
            ["layers"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M12.83 2.18a2 2 0 0 0-1.66 0L2.6 6.08a1 1 0 0 0 0 1.83l8.58 3.91a2 2 0 0 0 1.66 0l8.58-3.9a1 1 0 0 0 0-1.83z" },
                new Element { Kind = Kind.Path, Data = "M2 12a1 1 0 0 0 .58.91l8.6 3.91a2 2 0 0 0 1.65 0l8.58-3.9A1 1 0 0 0 22 12" },
                new Element { Kind = Kind.Path, Data = "M2 17a1 1 0 0 0 .58.91l8.6 3.91a2 2 0 0 0 1.65 0l8.58-3.9A1 1 0 0 0 22 17" }
            },
            // lucide: home —— 房子，用于「主页与入口」
            ["home"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M15 21v-8a1 1 0 0 0-1-1h-4a1 1 0 0 0-1 1v8" },
                new Element { Kind = Kind.Path, Data = "M3 10a2 2 0 0 1 .709-1.528l7-6a2 2 0 0 1 2.582 0l7 6A2 2 0 0 1 21 10v9a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2z" }
            },
            // lucide: package —— 包裹，用于「下载与资源」
            ["package"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M11 21.73a2 2 0 0 0 2 0l7-4A2 2 0 0 0 21 16V8a2 2 0 0 0-1-1.73l-7-4a2 2 0 0 0-2 0l-7 4A2 2 0 0 0 3 8v8a2 2 0 0 0 1 1.73z" },
                new Element { Kind = Kind.Path, Data = "M12 22V12" },
                new Element { Kind = Kind.Path, Data = "M3.29 7 L12 12 L20.71 7" },
                new Element { Kind = Kind.Path, Data = "m7.5 4.27 9 5.15" }
            },
            // lucide: user-round —— 圆角头肩，用于「账号与皮肤」
            ["user-round"] = new List<Element>
            {
                new Element { Kind = Kind.Circle, Cx = 12, Cy = 8, R = 5 },
                new Element { Kind = Kind.Path, Data = "M20 21a8 8 0 0 0-16 0" }
            },
            // lucide: swatch-book —— 色板册，用于「外观」
            ["swatch-book"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M11 17a4 4 0 0 1-8 0V5a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2Z" },
                new Element { Kind = Kind.Path, Data = "M16.7 13H19a2 2 0 0 1 2 2v4a2 2 0 0 1-2 2H7" },
                new Element { Kind = Kind.Path, Data = "M 7 17h.01" },
                new Element { Kind = Kind.Path, Data = "m11 8 2.3-2.3a2.4 2.4 0 0 1 3.404.004L18.6 7.6a2.4 2.4 0 0 1 .026 3.434L9.9 19.8" }
            },
            // lucide: wallpaper —— 屏幕 + 山与太阳，用于「背景与音乐」（背景图/壁纸）
            ["wallpaper"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M12 17v4" },
                new Element { Kind = Kind.Path, Data = "M8 21h8" },
                new Element { Kind = Kind.Path, Data = "m9 17 6.1-6.1a2 2 0 0 1 2.81.01L22 15" },
                new Element { Kind = Kind.Circle, Cx = 8, Cy = 9, R = 2 },
                new Element { Kind = Kind.Rect, X = 2, Y = 3, Width = 20, Height = 14, Radius = 2 }
            },
            // lucide: folder-down —— 文件夹带下箭头，用于「下载与资源」
            ["folder-down"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.69-.9L9.6 3.9A2 2 0 0 0 7.93 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2Z" },
                new Element { Kind = Kind.Path, Data = "M12 10v6" },
                new Element { Kind = Kind.Path, Data = "m15 13-3 3-3-3" }
            },
            // lucide: megaphone —— 喇叭，用于「通知与更新」
            ["megaphone"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M11 6a13 13 0 0 0 8.4-2.8A1 1 0 0 1 21 4v12a1 1 0 0 1-1.6.8A13 13 0 0 0 11 14H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2z" },
                new Element { Kind = Kind.Path, Data = "M6 14a12 12 0 0 0 2.4 7.2 2 2 0 0 0 3.2-2.4A8 8 0 0 1 10 14" },
                new Element { Kind = Kind.Path, Data = "M8 6v8" }
            },
            // lucide: image-play —— 图片 + 播放三角，用于「背景与音乐」（背景图 + BGM）
            ["image-play"] = new List<Element>
            {
                new Element { Kind = Kind.Path, Data = "M15 15.003a1 1 0 0 1 1.517-.859l4.997 2.997a1 1 0 0 1 0 1.718l-4.997 2.997a1 1 0 0 1-1.517-.86z" },
                new Element { Kind = Kind.Path, Data = "M21 12.17V5a2 2 0 0 0-2-2H5a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h6" },
                new Element { Kind = Kind.Path, Data = "m6 21 5-5" },
                new Element { Kind = Kind.Circle, Cx = 9, Cy = 9, R = 2 }
            },
            // lucide: panel-top —— 窗口 + 顶栏，用于「主页与入口」（主界面 / 首页版式）
            ["panel-top"] = new List<Element>
            {
                new Element { Kind = Kind.Rect, X = 3, Y = 3, Width = 18, Height = 18, Radius = 2 },
                new Element { Kind = Kind.Path, Data = "M3 9h18" }
            }
        };

        /// <summary>按元素定义构建 24×24 描边容器；找不到名称返回 null。</summary>
        public static Canvas Build(string name, Binding foregroundBinding)
        {
            if (!Icons.TryGetValue(name, out var elements) || elements == null)
                return null;

            var canvas = new Canvas
            {
                Width = 24d,
                Height = 24d,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false
            };

            foreach (var el in elements)
            {
                Shape shape;
                switch (el.Kind)
                {
                    case Kind.Path:
                        shape = new System.Windows.Shapes.Path
                        {
                            Data = (Geometry)new GeometryConverter().ConvertFromString(el.Data)
                        };
                        break;
                    case Kind.Circle:
                        var ellipse = new Ellipse
                        {
                            Width = el.R * 2d,
                            Height = el.R * 2d
                        };
                        Canvas.SetLeft(ellipse, el.Cx - el.R);
                        Canvas.SetTop(ellipse, el.Cy - el.R);
                        if (el.Filled)
                            ellipse.SetBinding(Shape.FillProperty, foregroundBinding);
                        shape = ellipse;
                        break;
                    case Kind.Rect:
                        var rect = new Rectangle
                        {
                            Width = el.Width,
                            Height = el.Height,
                            RadiusX = el.Radius,
                            RadiusY = el.Radius
                        };
                        Canvas.SetLeft(rect, el.X);
                        Canvas.SetTop(rect, el.Y);
                        shape = rect;
                        break;
                    default:
                        continue;
                }

                if (!el.Filled)
                {
                    shape.Fill = null;
                    shape.SetBinding(Shape.StrokeProperty, foregroundBinding);
                    shape.StrokeThickness = 2d;
                    shape.StrokeLineJoin = PenLineJoin.Round;
                    shape.StrokeStartLineCap = PenLineCap.Round;
                    shape.StrokeEndLineCap = PenLineCap.Round;
                }
                canvas.Children.Add(shape);
            }

            return canvas;
        }
    }
}
