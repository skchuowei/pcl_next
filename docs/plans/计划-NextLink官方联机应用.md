# 计划-NextLink 官方联机应用（独立应用 + 官方扩展）

> 状态：**第一版已落地**（2026-12-19）。目标是一句话：把联机内核做成独立应用 NextLink，
> 让其它启动器「下载 → 传参 → 读一行 JSON」就能加入 Next 大厅，不必自己实现 EasyTier 与大厅协议。

## 1. 目标

1. 新增独立命令行应用 **NextLink**（`NextLink/`，net10.0，引用 `PCL.Core`），复用 `PclLinkSession`
   等联机内核：加入 / 创建 / 状态 / 停止 / 联机方式设置 / 交互菜单。
2. 对外提供稳定的**启动器传参协议 v1**：`NextLink.exe --join <邀请码> --json`，
   stdout 输出 NDJSON 事件，就绪事件带 `address`（`127.0.0.1:<端口>`），也可 `--ready-file` 落盘。
3. 新增**官方扩展** `official.nextlink`（L0，`extensions/official.nextlink/`）：`plugin.json` + 5 个 `.cmd` 工具，
   安装后可在「设置 → 扩展 → 扩展提供的工具」里加入 / 创建 / 设置联机方式 / 状态 / 停止。
4. **联机方式与功能完成度**：`PCL.Core.Link.PclLinkModes` 作为唯一真源，`modes` / `config` 命令与文档都从它取。
   - `next`（Next 大厅）：已完成 100%
   - `ce`（PCL2-CE 大厅）：未实现 0%
   - `terracotta`（陶瓦大厅）：未实现 0%

## 2. 前置条件与阻塞项

- 依赖已有 `PCL.Core.Link`（`PclLinkSession` / `PclLinkEasyTier` / `PclLinkGate` / `PclLinkCode`）与
  `%APPDATA%\PCL\Link\EasyTier`（与 pcl-next 共用）。
- 阻塞项：`ce` / `terracotta` 的邀请码解析与 Scaffolding 参数目前在 GUI 工程 `ModLinkInterop`
  里（依赖 `pcl-next` 宿主），尚未下沉到 `PCL.Core`；需先做一次「下沉到 Core」的搬迁才能接入 NextLink。
- 未做：图形界面壳（托盘窗口）、与 GUI 联机页的状态互通（两者各自维护会话文件）。

## 3. 现状分析

- `PCL.Cli` 的 `link` 子命令已经能建房 / 加入 / 状态 / 停止，但面向开发者自测，命令面偏测试用；
- 没有面向第三方启动器的「一行命令 + 机器可读输出」契约；
- 没有把联机能力以「官方扩展」形式挂到扩展系统里；
- 没有统一的「联机方式 + 功能完成度」对外口径。

## 4. 改动文件清单

新增：

| 文件 | 说明 |
|---|---|
| `NextLink/NextLink.csproj` | 独立应用工程：`net10.0` Exe、`PclIsGuiFree`、输出到 `$(PclTreeRoot)nextlink\` |
| `NextLink/Program.cs` | 命令行、NDJSON 事件、交互菜单、`link tunnel` 兼容（准入网关子进程） |
| `NextLink/NextLinkConfig.cs` | `%APPDATA%\PCL\NextLink\config.json` 的读写 |
| `PCL.Core/Link/PclLinkModes.cs` | 联机方式目录 + 完成度（唯一真源） |
| `PCL.Core.Tests/PclLinkModesTests.cs` | 4 例单测：id 唯一、完成度标注、别名解析、未知值失败 |
| `extensions/official.nextlink/plugin.json` | 官方扩展清单（L0，5 个 external.tool） |
| `extensions/official.nextlink/tools/*.cmd` | 5 个交互脚本（join / create / mode / status / stop） |
| `extensions/official.nextlink/README.md` | 扩展说明 + 功能完成度表 |
| `docs/NextLink-传参协议.md` | 启动器接入契约 v1 |
| `docs/plans/计划-NextLink官方联机应用.md` | 本文件 |

明确不做：

- 不 fork / 重编 EasyTier 源码（沿用官方发行包 + 内核参数，避免许可与升级负担）；
- 不改 GUI 联机页、`ModLinkInterop`、`PCL.Cli`；
- 不实现 `ce` / `terracotta` 的联机链路（本版只登记并标注 0%）；
- 不做图形界面（本版为命令行 + 交互菜单）。

## 5. 改动要点

- `NextLink.Program`：
  - 命令解析支持 `--key value` / `--key=value`；顶层 `--join <码>` 等价 `join <码>`；
  - `join`：`PclLinkCode.ExtractCode` 取码 → `PclLinkSession.JoinAsync` → 输出 `ready`；
    本地端口被占用时自动顺延；`--json` 输出 NDJSON，缺省输出人读文案；
  - `create`：`PclLinkSession.CreateAsync`（要求 `--port`，默认 25565）；
  - `status` / `stop`：`PclLinkSession.Load` / `PclLinkSession.Stop`；
  - `tunnel`（以及 `link tunnel`）：供 `PclLinkSession.StartGateTunnel` 以
    `<exe> link tunnel --config ... --log ...` 拉起常驻网关隧道子进程；
  - 无参数且交互终端：交互菜单（加入 / 创建 / 设置联机方式 / 状态 / 停止）。
- `PclLinkModes`：`PclLinkMode`（Next / PclCe / Terracotta）+ `PclLinkModeCompletion`（Planned / Partial / Complete），
  `All` 列表带 `Id` / `Name` / `Summary` / `Percent`；未实现方式 `Implemented == false`，
  `join` / `create` 选到它返回 `mode_not_implemented`（退出码 3）并原样给出完成度说明。
- 官方扩展为 L0 声明式：宿主只登记外部工具，不加载任何程序集；`.cmd` 先找扩展 `tools\NextLink.exe`，
  再找 `%APPDATA%\PCL\NextLink\NextLink.exe`。
- `PCL.Core` 同步小改（兼容性增强，不改既有调用约定）：
  - `PclLinkEasyTier.Launch`：给 cmd/sh 子进程重定向 stdin/stdout/stderr（读走丢弃），
    联机核心不再继承调用方的标准句柄；
  - `PclLinkSession.FindHostHostname` / `ParseCliHostServicePort`：同时认 `pclcli-host-<服务端口>` 主机名并从中取 MC 端口，
    加入 NextLink / PCL.Cli 房主时不用再显式传 `--port`。
- `NextLink.Program` 启动时把自身标准输入/输出/错误句柄设为不可继承（Windows `SetHandleInformation`）：
  根治「启动器用管道读 NextLink 输出时，后台常驻的 cmd → easytier-core 占着管道写端、NextLink 退出后仍等不到 EOF」。
- `join` / `create` 抛异常（超时 / 取消 / 握手失败）时先 `PclLinkSession.Stop(workDir)` 停掉已拉起的节点再抛出，不留残留进程占端口。
- `create` 的 ready 事件新增 `listenPort`（房主 EasyTier 监听端口，供 `--direct <房主IP>:<listenPort>` 用）。

## 6. 回归影响面

- 全部为新增文件；共享代码只动了 `PCL.Core` 两处（新增 `PclLinkModes` 静态类；
  `PclLinkEasyTier.Launch` 重定向子进程标准流；`PclLinkSession` 增加 CLI 房主主机名识别与端口解析），
  均为向后兼容的增量改动，不影响 GUI / CLI / 既有单测。
- 运行期状态文件名 `link\session.json`、`link\identity.json` 与 `PCL.Cli` 相同；
  NextLink 默认 workdir 为 `%APPDATA%\PCL`（与 `pcl-next` 数据目录一致），
  与自测用 `pclcli --workdir` 互不冲突。

## 7. 验证步骤

1. `dotnet build NextLink\NextLink.csproj -c Release -r win-x64` → 0 错误，产物在 `bin-net10\Dev\<版本>-<构建号>\win-x64\nextlink\NextLink.exe`；
2. `NextLink.exe --version`、`modes`、`modes --json`、`config --mode ce`（应提示未实现 0%）、
   `join <码> --json`（mode=ce 时退出码 3、`mode_not_implemented`）、`join BAD --json`（退出码 2）、
   `status --json`（无会话 `running:false`）；
3. `dotnet test PCL.Core.Tests -c Release -r win-x64 --filter PclLinkModesTests` → 4 例通过；
4. 实机联机验证（双机 / 真实房间）由用户侧执行。

本轮实测（2026-12-19）：

- 构建 0 错误；`--version` → `NextLink 1.0.0（协议 v1，EasyTier 2.6.4）`；
- `modes` 三条方式与完成度输出正确；`config --mode ce` 保存并提示「未实现 0%」；
- mode=ce 时 `join` 返回 `mode_not_implemented`，退出码 3；坏邀请码退出码 2；`status --json` → `{"event":"status","running":false}`；
- 端到端同机双会话（公共节点可达）：`create --port 25565 --json` → `ready`（邀请码 `BD28C-QAJGU-91e8ebfa`、`listenPort:30001`）；
  `join <码> --json`（不传 `--port`）2.7s 就绪：`address=127.0.0.1:30002`、`remotePeers=1`，`status` 显示 `running:true/processAlive:true/nodeAlive:true`；
  本地 `127.0.0.1:30002` 可建立 TCP 连接（overlay 端口转发生效）；
- `stop` 能杀掉 cmd + easytier-core 进程树并清掉 `session.json`（两端都验证过）；
- 管道捕获（`RedirectStandardOutput` + `ReadToEnd`）：NextLink 退出后 2.6s 正常 EOF，后台联机核心仍在运行；
- 超时 / 失败路径：join 失败后无残留 easytier-core 进程与状态文件；
- `--direct 127.0.0.1:<listenPort>` 实测 EasyTier 报 `10049 AddrNotAvailable`（回环直连不可用），
  应填房主局域网 / 公网 IP，已在传参协议文档注明；
- 单测 `PclLinkModesTests` 4/4 通过。

## 8. 回滚方案

- 删除 `NextLink/`、`extensions/official.nextlink/`、`PCL.Core/Link/PclLinkModes.cs`、
  `PCL.Core.Tests/PclLinkModesTests.cs`、`docs/NextLink-传参协议.md` 与本文件即可完全回退；
- 不影响任何既有代码与产物。