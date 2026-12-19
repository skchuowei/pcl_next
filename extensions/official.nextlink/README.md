# NextLink 官方联机扩展（official.nextlink）

把 pcl-next 的联机内核（EasyTier + Next 大厅协议）做成一个**独立应用 NextLink**，
安装本扩展后可在「设置 → 扩展 → 扩展提供的工具」里直接使用，也供其它启动器用命令行传参接入 Next 大厅。

- 扩展级别：L0（声明式，只登记外部工具，不在启动器进程里执行任何代码）
- **完全自包含**：`NextLink.exe`（自包含单文件，不依赖本机 .NET）与源码都在本扩展目录里，不改 pcl-next 本体；
  安装后从「设置 → 扩展 → 扩展提供的工具」里点运行，`.cmd` 直接调用包内 `tools\NextLink.exe`，
  也回退查找 `%APPDATA%\PCL\NextLink\NextLink.exe`（与 pcl-next 共用 `%APPDATA%\PCL\Link\EasyTier`）。

## 目录结构

| 路径 | 是否进 `.pclnx` 包 | 说明 |
|---|---|---|
| `plugin.json` | ✅ | 扩展清单（L0，5 个 `external.tool`） |
| `tools/*.cmd` | ✅ | 5 个交互脚本（join / create / mode / status / stop） |
| `tools/NextLink.exe` | ✅ | 自包含单文件 exe（win-x64，裁剪+压缩后约 12 MB） |
| `src/` | ❌ | NextLink 源码工程：`Program.cs` / `NextLinkConfig.cs` / `Link\*.cs`（随扩展 vendored 的联机内核，命名空间仍为 `PCL.Core.Link`，不引用本体工程） |
| `docs/` | ❌ | 传参协议与计划文档 |
| `packages/` | ❌ | 预打包的 `.pclnx`（供 raw 下载 / Release 附件） |

## 重新编译与打包

```powershell
# 重新编译 exe 并打出 packages\official.nextlink-<版本>.pclnx
pwsh scripts\New-OfficialNextLinkPackage.ps1
# 只打包（不重新编译）
pwsh scripts\New-OfficialNextLinkPackage.ps1 -SkipPublish
```

`NextLink.csproj` 用 `PublishTrimmed=true` + `TrimMode=partial` + `EnableCompressionInSingleFile=true`
控制体积（37 MB → 12 MB，低于扩展市场 32 MB 的包上限）；裁剪会默认关闭反射式 JSON，
工程里已显式打开 `JsonSerializerIsReflectionEnabledByDefault`（`config.json` / `session.json` 依赖它）。

## 提供的工具

| 工具 | 作用 |
|---|---|
| NextLink · 加入大厅 | 输入邀请码加入 Next 大厅，就绪后给出 `127.0.0.1:<端口>` 连接地址 |
| NextLink · 创建大厅 | 创建 Next 大厅并生成邀请码（房主需先开局域网并给出端口） |
| NextLink · 设置联机方式 | 查看各联机方式与功能完成度，设置默认方式 |
| NextLink · 查看联机状态 | 显示当前会话、连接地址、远端节点数 |
| NextLink · 停止联机 | 停止当前会话并清理状态文件 |

## 功能完成度

### 联机方式

| id | 联机方式 | 完成度 | 说明 |
|---|---|---|---|
| `next` | Next 大厅 | **已完成 100%** | pcl-next 自研大厅协议：EasyTier 公共节点 + 大厅握手 + 准入网关；支持加入 / 创建，`--direct` 可作直连兜底 |
| `ce` | PCL2-CE 大厅 | **未实现 0%** | U/ 码与数字码的解析、Scaffolding 参数尚未移植进 NextLink；选中后会被明确拒绝 |
| `terracotta` | 陶瓦大厅 | **未实现 0%** | 25 位 Base34 陶瓦码尚未移植进 NextLink；选中后会被明确拒绝 |

### 能力清单

| 能力 | 完成度 |
|---|---|
| 加入 Next 大厅（短码、房主端口自动识别、大厅协议自动问端口、准入网关、`--json` / `--ready-file` 输出） | 已完成 100% |
| 本地端口被占用时自动顺延 | 已完成 100% |
| 直连兜底 `--direct <房主公网/局域网IP>:<listenPort>` | 已完成 100% |
| 创建大厅（EasyTier 固定 overlay IP + 端口白名单；ready 事件带 `listenPort`，同机双端已实测互通） | 基础可用 85% |
| 状态 / 停止 | 已完成 100% |
| 联机方式设置与完成度展示（`modes` / `config`） | 已完成 100% |
| 图形界面（类陶瓦的独立窗口 / 托盘） | 未实现 0%（当前为命令行 + 交互菜单） |
| PCL2-CE / 陶瓦 互通 | 未实现 0% |

## 其它启动器传参

协议与示例见本扩展目录 `docs/NextLink-传参协议.md`（源码仓库内路径 `extensions/official.nextlink/docs/`）。最小用法：

```
NextLink.exe --join <邀请码> --json
→ {"event":"ready","address":"127.0.0.1:25565","port":25565,...}
```