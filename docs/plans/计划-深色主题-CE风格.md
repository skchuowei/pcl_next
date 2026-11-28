# 计划：深色主题改按 PCL2-CE 风格

> 触发：2026-11-22 用户给出 PCL2-CE 深色设置页截图，要求「按这个 CE 的风格改深色模式」。
> 范围：仅 `PCL_NEXT_Windows`（dev-Windows）的深色主题（`UiLauncherTheme=100`），
> 不动亮色主题、不动分支/发布纪律、不动平台线。

## 1. 目标

把深色主题从当前「深蓝灰玻璃」调成 CE 深色的观感：

1. 顶部标题栏在深色下保持**强调蓝**（不是深色），白字、选中页为白色胶囊 + 蓝图标/文字；
2. 页面底为**深色（近黑蓝）**，侧栏与卡片是**抬起的灰面板**（侧栏比卡片略深），
   与当前「侧栏/卡片比页面更暗」的关系相反；
3. 卡片/输入框带**细蓝灰描边**，卡片标题为亮蓝，可选项、滑条、滚动条为强调蓝；
4. 文字色为偏冷的近白（`#E7F3FF`），分组小标题维持暗灰。

判定标准：深色下与 CE 截图同一观感（蓝顶栏 / 深底 / 灰面板 / 蓝描边 / 蓝标题）；
亮色（龙猫蓝等）外观与改动前完全一致。

## 2. 前置条件与阻塞项

- 依赖已落地的深色基线（`Modules/ModSecret.cs` 的 `ThemeDarkId=100` 分支）与「卡片透光材质」链路
  （`ColorBrushCardGlass` / `ColorSidebarGlass` / `ApplyBackdropTint`）。
- 颜色来源：本地 `D:\bing\MC\PCL2-CE` 的 `PCL.Core/UI/Theme/ToneProfileConfig.cs`
  （`DefaultDark`：L1 .96 / L2 .75 / L3 .6 / L4 .65 / L5 .45 / L6 .25 / L7 .225 / L8 .2）与
  截图取样，按 OKLCH→sRGB 折算得到下表。
- 无外部依赖、无联网、不触碰授权条款。

## 3. 现状分析

- 当前深色是 HSL 派生：Color6/7/8 亮度 21/17/14 且饱和度被压到 21~30%，出来偏深蓝灰；
  卡片 `ColorCard` 亮度 20、侧栏 13，**都比页面底更暗**，与 CE 的层次相反。
- 深色标题栏在 `ThemeRefreshMain` 里按 HSL 亮度 22/26/22 生成，是深色条；
  CE 深色标题栏直接用强调色 `ColorBrush3`（`FormMain.xaml` 的 `BackgroundBrush="{DynamicResource ColorBrush3}"`）。
- 卡片只有底色、没有描边；CE 卡片有 1px 蓝灰描边（Color5 `#38577E`）。
- 输入框底色取 `ColorBrushHalfWhite`（深色 = 13% 白），在卡片上偏亮；CE 输入框比卡片更暗。

## 4. 改动文件清单

| 文件 | 改动 |
|---|---|
| `Modules/ModSecret.cs` | 深色分支改为 CE token；新增 `ColorBrushCardBorder` / `ColorBrushCardTitle` / `ColorBrushInput`；侧栏与卡片同透明度不同底色；深色标题栏改强调蓝；深色页面底改近黑蓝 |
| `Application.xaml` | 新增三个语义键的亮色默认值；`TextBox` / `PasswordBox` / `ComboBox` 背景改 `ColorBrushInput` |
| `Controls/MyTextBox.cs`、`Controls/MyComboBox.cs` | `BackColorName` 改 `ColorBrushInput` |
| `Controls/MyCard.cs` | 卡片描边绑定 `ColorBrushCardBorder`；标题默认色改 `ColorBrushCardTitle`（悬停回落也用它） |
| `FormMain.xaml.cs` | `ApplyBackdropTint` 无背景图时侧栏/卡片分别取各自画刷（alpha 同档，底色不同）；深色「经典磨砂」蒙层调亮到 CE 面板档 |

明确不做：不动亮色公式与亮色画刷；不改 `ThemeDarkId` 号段与设置项；不动主题解锁；不动平台线。

## 5. 改动要点

### 5.1 深色 token（CE `DefaultDark` 折算）

| 键 | 深色值 | 用途 |
|---|---|---|
| Color1 | `#E7F3FF` | 主文字 |
| Color2 | `#68B0FF` | 亮蓝：卡片标题 / 悬停强调 |
| Color3 | `#2A80E3` | 强调蓝：标题栏 / 选中项 / 滑条 |
| Color4 | `#5291DF` | 次强调（滚动条等） |
| Color5 | `#38577E` | 蓝灰描边（卡片 / 控件） |
| Color6 | `#18222F` | 次级面 |
| Color7 | `#151C26` | 输入聚焦底 / 深槽 |
| Color8 | `#12161D` | 最深层 |
| ColorBg0 | `#38577E` | 控件描边（CE 中 Bg0=Color5） |
| Gray1..8 | `F2 / AE / 80 / 8F / 55 / 22 / 1C / 16` | 中性阶（CE 灰度） |
| Card | `#2D323A` @ α242 | 浮层卡片（下载面板等） |
| CardGlass | `#30353E` @ α230 | 深色面板（叠在页面底上 ≈ `#2D323A`） |
| SidebarGlass | `#2A2B32` @ α230 | 侧栏（叠底后 ≈ `#27282E`，比卡片深一档） |
| Popup / Tooltip / Overlay | `#2C3037` / `#343B45` / `#EE0A0D12` | 下拉 / 气泡 / 遮罩 |
| CardBorder | `#38577E` | 卡片 1px 描边 |
| CardTitle | `#68B0FF` | 卡片标题 |
| Input | `#262B33` | 输入框底（比卡片暗） |

### 5.2 标题栏与页面底

- 深色标题栏：三段渐变全部取 `Color3`（CE 即纯强调色），不再按亮度 22/26 生成。
- 深色页面底：非彩色 `#161B24`；彩色渐变亮度 10→15（保持「深色 + 色相微动」）。

### 5.3 侧栏 / 卡片同档

- 两者 alpha 仍同为 230（保持「左右厚度一致」的既有约束），底色分别取 `SidebarGlass` / `CardGlass`。
- `ApplyBackdropTint` 无背景图时不再把侧栏画刷塞给卡片，分别取各自资源；
  有背景图时仍共用同一块 tint 画刷（避免背景图下左右割裂）。

### 5.4 按钮（严格照 CE 的 MyButton）

CE 的按钮没有单独的「按钮底色」概念，全部走既有 token：

| 状态 | 描边 / 文字 | 底色 |
|---|---|---|
| Normal 常态 | `ColorBrush1` = `#E7F3FF` | `ColorBrushHalfWhite` = `#2B2B2B @ α85`（33%，几乎贴住卡片） |
| Normal 悬停 | `ColorBrush3` = `#2A80E3` | `ColorBrush7` = `#151C26` |
| Highlight 常态 | `ColorBrush2` = `#68B0FF` | 同上（HalfWhite） |
| Highlight 悬停 | `ColorBrush3` | `ColorBrush7` |
| Red 常态 / 悬停 | `RedDark` / `RedLight` | HalfWhite / `RedBack` |
| 禁用 | `Gray4` = `#8F8F8F` | HalfWhite |

- 文字颜色沿用 XAML 里 `LabText.Foreground = PanFore.BorderBrush` 的绑定，随描边一起变色。
- 因此 `ColorBrushHalfWhite` 的深色值必须是「33% 的 #2B2B2B」，不能再用「13% 白」——
  否则按钮会糊成一块奶白方块（上一版实测问题就出在这里）。

## 6. 回归影响面

- 深色下所有页面（卡片、列表、输入框、下拉、滑条、滚动条、标题栏、侧栏）。
- 亮色：仅新增键的默认值（描边 Transparent、标题 ColorBrush1、输入 #55FFFFFF），视觉应无变化。
- 使用 `ColorBrushBg0` 的控件（TextBox/PasswordBox/ComboBox/MySlider/MyColorEdit）在深色下描边变蓝灰。
- 不涉及动画键名，`AaColor` 引用不变。

## 7. 验证步骤

1. `dotnet build pcl-next/pcl-next.csproj -c Release -r win-x64 --self-contained`，要求 0 错误。
2. 运行深色（`UiLauncherTheme=100`），抓设置页截图与 CE 参考图对比：
   - 标题栏为蓝、选中页白色胶囊；侧栏灰、卡片比侧栏亮、卡片有蓝灰描边；
   - 卡片标题为亮蓝；输入框比卡片暗且描边蓝灰；滚动条蓝。
3. 切回「深色」以外的主题（如 0 龙猫蓝），确认与改动前一致。

## 8. 回滚方案

- 本轮改动集中在 `ModSecret.cs` 深色分支 + 4 处资源引用，`git revert` 对应提交即可；
  `ColorBrushCardBorder/CardTitle/Input` 保留不会影响亮色（默认值即原行为）。
