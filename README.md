# pcl-next（NeoPCL）

> 把 PCL2 的内核搬进 C# / .NET 10，并往下长出自己的下载引擎、联机大厅、扩展系统与服务端面板。

[![Stars](https://img.shields.io/github/stars/skchuowei/pcl_next?style=flat&label=Stars&labelColor=444444&color=eac54f)](https://github.com/skchuowei/pcl_next)
[![Issues](https://img.shields.io/github/issues/skchuowei/pcl_next?style=flat&label=Issues&labelColor=444444&color=1F883D)](https://github.com/skchuowei/pcl_next/issues)
[![.NET](https://img.shields.io/badge/.NET-10-512BD4?style=flat&logo=dotnet&logoColor=white)](#)
[![Windows](https://img.shields.io/badge/Windows-WPF-0078D4?style=flat&logo=windows&logoColor=white)](#)
[![Linux](https://img.shields.io/badge/Linux-net10.0-FCC624?style=flat&logo=linux&logoColor=black)](#)
[![Android](https://img.shields.io/badge/Android-net10.0-3DDC84?style=flat&logo=android&logoColor=white)](#)
[![Version](https://img.shields.io/badge/version-2.1010--1519-2E7CD7?style=flat)](#)
[![Status](https://img.shields.io/badge/status-开发中-orange?style=flat)](#)
[![License](https://img.shields.io/badge/license-PCL%20分发有限许可-red?style=flat)](#许可证)

**标签**：`Minecraft` `启动器` `WPF` `.NET 10` `C#` `PCL2 fork` `联机` `Modrinth` `CurseForge` `EasyTier` `IPv6` `扩展系统` `Harmony` `多源下载` `跨平台`

pcl-next 是 [Meloong 的 PCL2](https://github.com/Meloong-Git/PCL) 的第三方修改版（fork）。它不只换皮：把原先留在 VB.NET 里的内核（下载 / 版本解析 / 启动）逐块迁到 C#，运行时升到 **.NET 10**，并向外扩出 **Windows / Linux / Android** 三条平台线（`net10.0-windows` / `net10.0-linux` / `net10.0-android`）。三条线各自独立演进，代码互不合并。

---

## 特性速览

| 模块 | 能做什么 |
|---|---|
| **下载内核** | 多源并行、首包竞速、断点续传、分块下载、限速、失败自动换源，独立工程可被 CLI / GUI 复用 |
| **联机大厅** | 房间与邀请码、成员列表与延迟、整合包同步（联机包）、EasyTier 组网、IPv6 直连、端口自动开放 |
| **Mod 生态** | Modrinth / CurseForge 搜索与安装、整合包安装 / 更新 / 导出、Mod 启停与批量汉化 |
| **实例管理** | 多版本实例隔离、Mod / 资源包 / 光影 / 数据包 / 插件分类管理、备份还原、实例导出 |
| **世界工具** | 世界列表、存档实体清理（掉落物 / 经验球 / 生物 / 盔甲架 / 展示框）、世界备份、世界文件翻译 |
| **服务端面板** | 一键开服、玩家管理、世界备份还原、日志高亮与故障诊断 |
| **扩展系统** | L0 声明式扩展 + L1 Harmony 代码级扩展（默认关闭）、扩展市场、依赖与自检 |
| **外观** | 主题色 / 背景图 / 透明度 / 动画曲线，独立的高级 UI 设置页 |
| **CLI 内核** | 无 GUI 的 `PCL.Cli`：版本清单、加载器（Forge / NeoForge）解析、离线自测 |

---

## 亮点功能

### 1. C# 下载引擎（`PCL.Download`）

从 VB 的 `NetThread` 整体重写为独立类库，同一套引擎同时服务 GUI 与 CLI。

- **多源并行**：同一文件的不同分块可摊到镜像与官方 CDN 上同时下载，参与源数可配。
- **首包竞速（hedge）**：主源迟迟不给首字节时，立即向另一个源发起同区间请求，谁先吐数据谁继续，另一个连接当场断开——把「能建连但不发数据」的死源从 30 秒超时压到约 1 秒。
- **断点续传与分块拼接**：分块账本独立于连接，失败只补未完成区间，支持 429 / 403 冷却与退避，避免失败即重拉的请求风暴。
- **慢源降级**：按实测吞吐给源排序，小文件（≤32MB）在竞速分出胜负后粘住赢家，不被慢源拖成 0 B/s。
- **对公益镜像克制**：BMCLAPI 等公益服务按主机关键字**每文件只保留一条连接**（`SingleConnectionHostKeywords`），单连接已能跑满带宽，不拿对方服务器换那点速度。
- **速度单位统一**：UI 侧一律 KB/s · MB/s · GB/s，避免 B/s 读数误导。

### 2. 联机大厅（`Modules/Link`）

把「和朋友一起玩」做成启动器里的一等公民，而不是外挂工具。

- 房主 / 成员两种角色，邀请码进房，成员卡片展示延迟与状态，详情页可直接复制连接地址。
- **联机包分发**：把整合包打成联机包，成员进房后直接同步，不用手动对齐 Mod 列表。
- **网络层可选**：EasyTier 公共节点组网（自带下载、校验、启停）、IPv6 直连探测、DDNS、防火墙规则与端口自动开放。
- 大厅状态机带自检用例（join / owner / transfer / sync / ipv6 / diag），联网问题可诊断而不是「玄学连不上」。

### 3. Mod 与整合包

- 资源搜索接 Modrinth / CurseForge，按类型分栏（Mod / 整合包 / 资源包 / 光影 / 数据包 / 插件）。
- 整合包支持安装、更新检查、导出与「整包下载」；安装过程有分阶段进度与并发视图。
- Mod 管理支持启用 / 禁用、批量汉化（内置翻译通道）、本地 Mod 导入与分类筛选。

### 4. 实例与世界

- 实例级隔离：每个版本独立配置 Mod、资源包、光影、数据包与启动参数。
- 备份 / 还原 / 导出：实例备份、世界备份、备份清理。
- 世界工具：世界列表、存档实体清理（离线扫描后按类型勾选，玩家实体不动，可清理前自动备份）、世界文件翻译。

### 5. 服务端面板

- 一键开服与运行状态、玩家管理（在线列表 / 白名单 / OP）、世界备份与还原、日志高亮与常见故障诊断（端口占用、EULA、世界加载失败等）。

### 6. 扩展系统（`Modules/Ext`）

- **L0 声明式**：只提供数据（镜像源、启动参数、外部工具），不加载程序集、不授予能力。
- **L1 代码级**：通过 Harmony（`MixinHost`）打补丁，必须同时满足「扩展页开关 + 非安全模式」，**默认关闭**，并需声明 `mixinAllow` 自查表。
- 扩展市场：清单校验、安装 / 更新 / 卸载、依赖与自检，权限能力（capabilities）在宿主就位前一律拒绝。

### 7. 官方热修复通道（`PCL.Core/Hotfix`）

不改版本号也能下发小补丁：通过 `official.hotfix` 通道校验并应用修复条目，出问题可回滚。

### 8. 外观与交互

- 主题色、背景图（含模糊与透明度）、窗口动画曲线、标题栏样式均可调，另设「高级 UI」页做细调。
- 自绘控件体系（卡片、按钮、滚动条、提示、加载动画），过渡页与页面切换带交叉动画。

### 9. 内核与 CLI（`PCL.Cli`）

- 无 GUI 的纯内核前端：版本清单解析、加载器（Forge / NeoForge）解析与安装计划、Maven 坐标处理。
- 支持离线自测（`selftest-offline`），CI 里可在没有桌面的环境下验证内核。

---

## 技术架构

| 工程 | 目标框架 | 职责 |
|---|---|---|
| `pcl-next` | `net10.0-windows`（WPF） | GUI 宿主：页面、控件、交互与模块编排 |
| `PCL.Download` | `net10.0` | 下载引擎（多源、分块、续传、限速、换源） |
| `PCL.Cli` | `net10.0` | 无 GUI 内核前端（版本 / 加载器 / 安装计划） |
| `MeloongCore` | `net10.0` | 基础设施：日志、网络、WPF 控件与工具 |
| `PCL.Core` | `net10.0` | 内核能力：热修复、联机、同步 |
| `PCL.Download.Tests` / `PCL.Core.Tests` / `MeloongCore/Tests` | `net10.0` | xUnit 回归用例（下载引擎、内核、工具） |

UI 与内核的分界是硬的：声明 `PclIsGuiFree=true` 的工程，引用闭包里一旦出现 WPF 程序集，构建直接失败。

---

## 构建

需要 **.NET 10 SDK**（Windows 桌面构建另需 Windows SDK / WPF 支持）。

```powershell
# 主程序（必须带 RID，落点由工程配置决定，不要再传 -o / -p:OutputPath）
dotnet build pcl-next\pcl-next.csproj -c Release -r win-x64

# 无 GUI 内核
dotnet build PCL.Download\PCL.Download.csproj -c Release
dotnet build PCL.Cli\PCL.Cli.csproj -c Release

# 回归测试
dotnet test PCL.Download.Tests\PCL.Download.Tests.csproj -c Release
```

产物落在 `pcl-next\bin-net10\<代号>\<版本名>-<构建号>\<RID>\`，发布制品另存 `ReleaseArtifacts\<代号>\<版本名>\<RID>\`（细则见 `AGENTS.md` §零）。

---

## 分支与平台

分支命名统一为 `<代号>-<平台>`：代号固定为 `dev` / `slush` / `alpha` / `beta` / `rc` 五个，分支名里不带版本号；版本号只出现在 tag 和发布说明里。

| 分支 | 平台 | 定位 |
|---|---|---|
| `dev-Windows` | Windows | **主线 / 功能开发线**。对外版本只从下面的发布线发布，dev 版本若对外发布会造成版本线冲突。当前开发版 `2.1010-1519`，`VersionCode = 101010519`。 |
| `slush-Windows` → `alpha-Windows` → `beta-Windows` → `rc-Windows` | Windows | 稳定化到正式版的逐级推进线（`rc` 即正式版 stable，**非候选版**，见《分支与发布规范》§1.5 裁决），对外制品只从这几条分支发布。 |
| `dev-linux` → `rc-linux` | Linux | Linux 平台线（独立工作区），推送须过 `kernel-guard.yml` 跨平台门禁。 |
| `feat/*` / `fix/*` | — | 短期分支：从对应的 `<代号>-<平台>` 拉出，修完合回原分支，不跨平台、不跨代号。 |
| `main` | — | 默认分支，指向最近一次稳定基线。 |

Android 线是独立的本地仓库（`net10.0-android`），目前只在本机演进、未推送到本仓库。

---

## 许可证

本仓库派生自 PCL2，遵循上游《PCL 分发有限许可》（详见根目录 [`LICENCE`](./LICENCE)）。请在遵守该许可的前提下合理使用；如有疑问请先查阅许可文本。

## 相关

- 上游 PCL2：<https://github.com/Meloong-Git/PCL>
- 发布说明与更新日志：[`ReleaseNotes/`](./ReleaseNotes)
- 开发规则与分支 / 发布规范：[`AGENTS.md`](./AGENTS.md)、[`分支与发布规范.md`](./分支与发布规范.md)
- 扩展规范：[`docs/扩展规范.md`](./docs/扩展规范.md)
