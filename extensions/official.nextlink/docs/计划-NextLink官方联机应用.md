# 计划-NextLink 官方联机应用（独立应用 + 官方扩展）

> 状态：**第一版已落地**（2026-12-19）；**同日按用户纠正改为「完全自包含的官方扩展」**
> （`extensions/official.nextlink/`，不动 pcl-next 本体）。
> 目标是一句话：把联机内核做成独立应用 NextLink，让其它启动器「下载 → 传参 → 读一行 JSON」就能加入 Next 大厅，
> 不必自己实现 EasyTier 与大厅协议。

## 1. 目标

1. 独立命令行应用 **NextLink**：源码与可执行文件全部放在官方扩展 `extensions/official.nextlink/` 内
   （`src/` 为 net10.0 源码工程，`tools/NextLink.exe` 为自包含单文件），**不引用、不修改 pcl-next 本体工程**。
2. 对外提供稳定的**启动器传参协议 v1**：`NextLink.exe --join <邀请码> --json`，
   stdout 输出 NDJSON 事件，就绪事件带 `address`（`127.0.0.1:<端口>`），也可 `--ready-file` 落盘。
3. **官方扩展** `official.nextlink`（L0，`extensions/official.nextlink/`）：`plugin.json` + 5 个 `.cmd` 工具 +
   包内 `tools/NextLink.exe`，安装后可在「设置 → 扩展 → 扩展提供的工具」里加入 / 创建 / 设置联机方式 / 状态 / 停止。
4. **联机方式与功能完成度**：`src/Link/PclLinkModes.cs`（命名空间仍为 `PCL.Core.Link`）作为唯一真源，
   `modes` / `config` 命令与文档都从它取。
   - `next`（Next 大厅）：已完成 100%
   - `ce`（PCL2-CE 大厅）：未实现 0%
   - `terracotta`（陶瓦大厅）：未实现 0%

### 1.1 结构调整说明（2026-12-19 第二轮，只标不删）

第一版曾把 NextLink 做成仓库顶层 `NextLink/` 工程、引用 `PCL.Core` 并小改了 `PCL.Core/Link/` 两处。
用户纠正「**是官方扩展，不是本体**」后已全部回退本体改动，改为：

- `extensions/official.nextlink/src/` 新建独立 `NextLink.csproj`（不引用 `PCL.Core`），
  把 `PCL.Core.Link` 联机内核 6 个文件（`PclLinkCode` / `PclLinkEasyTier` / `PclLinkGate` / `PclLinkModes` /
  `PclLinkScaffoldClient` / `PclLinkSession`，含第一版的修复与 `PclLinkModes`）**vendored** 到 `src/Link/`，
  命名空间保持 `PCL.Core.Link`；
- 第一版对 `PCL.Core` 的改动（`PclLinkEasyTier.Launch` 标准流重定向、`PclLinkSession` 识别 `pclcli-host-<端口>`
  与 `ParseCliHostServicePort`）随 `src/Link/PclLinkSession.cs`、`src/Link/PclLinkEasyTier.cs` 一起进入扩展；
  本体 `PCL.Core` 恢复原状，`PCL.Core.Tests/PclLinkModesTests.cs` 已删；
- `docs/NextLink-传参协议.md`、`docs/plans/计划-NextLink官方联机应用.md` 移入 `extensions/official.nextlink/docs/`；
- `tools/NextLink.exe` 改为**自包含单文件**（裁剪 + 压缩，约 12 MB），随 `.pclnx` 包一起分发。

## 2. 前置条件与阻塞项

- 依赖 `%APPDATA%\PCL\Link\EasyTier`（与 pcl-next 共用；缺失时 `PclLinkEasyTier` 自动下载）；
  扩展本身不依赖启动器任何程序集。
- 仓库根 `Directory.Build.props` 的 `PclRidGuard` 对仓库内任何工程生效，编译/发布必须传 `-r win-x64`；
  扩展工程不声明 `PclUseTreePath`，产物不落 `bin-net10` 三段树，而是直接 `PublishDir` 到扩展 `tools\`。
- 阻塞项：`ce` / `terracotta` 的邀请码解析与 Scaffolding 参数目前在 GUI 工程 `ModLinkInterop`
  里（依赖 `pcl-next` 宿主），尚未下沉到可 vendored 的联机内核；需先做一次「下沉」搬迁才能接入 NextLink。
- 未做：图形界面壳（托盘窗口）、与 GUI 联机页的状态互通（两者各自维护会话文件）。

### 2.1 扩展市场上架（2026-12-19 已落地）

- 独立发布仓：`https://github.com/skchuowei/pclnext-ext-nextlink`（公开；根 `plugin.json` 与包内清单一致，`tools/` 随仓；`.pclnx` 只作 Release 附件不进库）；
- Release：tag `v1.0.0`，唯一附件 `official.nextlink-1.0.0.pclnx`（7,140,345 字节，sha256 `80e5b196…c533d`，GitHub asset digest 一致）；
- Topic：`pclnext-plugin`（另加 `pcl-next`、`easytier`）；
- 手动触发 `pcl-next-market` 的 `build-index.yml` → `market/index.json` 已收录 `official.nextlink`（`generatedAt 2026-12-19T12:18:55Z`，与示例扩展共 2 条）；
- 为让市场条目的 `tags` 有内容，`plugin.json` 增加了 `tags` 字段并把 `homepage` 指向发布仓（包已重打）。

## 3. 现状分析

- `PCL.Cli` 的 `link` 子命令已经能建房 / 加入 / 状态 / 停止，但面向开发者自测，命令面偏测试用；
- 没有面向第三方启动器的「一行命令 + 机器可读输出」契约；
- 没有把联机能力以「官方扩展」形式挂到扩展系统里；
- 没有统一的「联机方式 + 功能完成度」对外口径。

## 4. 改动文件清单

全部位于 `extensions/official.nextlink/`（不改本体任何文件）：

| 文件 | 进包 | 说明 |
|---|---|---|
| `plugin.json` | ✅ | 官方扩展清单（L0，5 个 `external.tool`，`path` 为包内相对路径 `tools/nextlink-*.cmd`） |
| `tools/nextlink-{join,create,mode,status,stop}.cmd` | ✅ | 5 个交互脚本（先找 `%~dp0NextLink.exe`，再回退 `%APPDATA%\PCL\NextLink\NextLink.exe`） |
| `tools/NextLink.exe` | ✅ | 自包含单文件（win-x64，`PublishTrimmed=partial` + 压缩，约 12 MB） |
| `src/NextLink.csproj` | ❌ | 独立工程：`net10.0` Exe、`PclIsGuiFree`、自包含单文件、裁剪、显式开启反射 JSON |
| `src/Program.cs` | ❌ | 命令行、NDJSON 事件、交互菜单、`link tunnel` 兼容（准入网关子进程） |
| `src/NextLinkConfig.cs` | ❌ | `%APPDATA%\PCL\NextLink\config.json` 的读写 |
| `src/Link/PclLink*.cs`（6 个） | ❌ | 随扩展 vendored 的联机内核（含 `PclLinkModes` 联机方式目录与完成度） |
| `README.md` | ✅ | 扩展说明 + 目录结构 + 功能完成度表 + 重编/打包命令 |
| `docs/NextLink-传参协议.md` | ❌ | 启动器接入契约 v1 |
| `docs/计划-NextLink官方联机应用.md` | ❌ | 本文件 |
| `packages/official.nextlink-1.0.0.pclnx` | — | 预打包扩展包（`plugin.json` 在包根，只含上表 ✅ 的 8 个文件） |

另新增打包脚本：`scripts/New-OfficialNextLinkPackage.ps1`（`-SkipPublish` 可只打包不重编）。

明确不做：

- 不 fork / 重编 EasyTier 源码（沿用官方发行包 + 内核参数，避免许可与升级负担）；
- 不改 GUI 联机页、`ModLinkInterop`、`PCL.Cli`，**不改 `PCL.Core` / `pcl-next` 本体任何文件**；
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
- 联机内核（vendored，随 `src/Link/` 一起进扩展，不再改本体）：
  - `PclLinkEasyTier.Launch`：给 cmd/sh 子进程重定向 stdin/stdout/stderr（读走丢弃），
    联机核心不再继承调用方的标准句柄；
  - `PclLinkSession.FindHostHostname` / `ParseCliHostServicePort`：同时认 `pclcli-host-<服务端口>` 主机名并从中取 MC 端口，
    加入 NextLink / PCL.Cli 房主时不用再显式传 `--port`。
- `NextLink.Program` 启动时把自身标准输入/输出/错误句柄设为不可继承（Windows `SetHandleInformation`）：
  根治「启动器用管道读 NextLink 输出时，后台常驻的 cmd → easytier-core 占着管道写端、NextLink 退出后仍等不到 EOF」。
- `join` / `create` 抛异常（超时 / 取消 / 握手失败）时先 `PclLinkSession.Stop(workDir)` 停掉已拉起的节点再抛出，不留残留进程占端口。
- `create` 的 ready 事件新增 `listenPort`（房主 EasyTier 监听端口，供 `--direct <房主IP>:<listenPort>` 用）。
- 体积与裁剪（`src/NextLink.csproj`）：
  - `SelfContained=true` + `PublishSingleFile=true` + `EnableCompressionInSingleFile=true` → 未裁剪 37.6 MB；
  - 加 `PublishTrimmed=true` + `TrimMode=partial`（只裁框架库、不裁本程序集）→ 约 12.3 MB（< 扩展市场 `PackageMaxBytes` 32 MB）；
  - 裁剪后 .NET 默认关闭反射式 `JsonSerializer`（实测 `config` 保存报「Reflection-based serialization has been disabled」），
    因此在 csproj 同时设 `JsonSerializerIsReflectionEnabledByDefault=true` 与
    `RuntimeHostConfigurationOption System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault=true` 后恢复。

## 6. 回归影响面

- 本体零改动：`PCL.Core` / `PCL.Core.Tests` / `pcl-next` / `PCL.Cli` 均恢复为基线（提交 `c9dee2e`），不新增/不修改任何本体代码与单测；
- 运行期状态文件名 `link\session.json`、`link\identity.json` 与 `PCL.Cli` 相同；
  NextLink 默认 workdir 为 `%APPDATA%\PCL`（与 `pcl-next` 数据目录一致），与自测用 `pclcli --workdir` 互不冲突。
- 由于内核是 vendored 副本：以后修联机内核 bug 需同时改本体 `PCL.Core/Link` 与扩展 `src/Link`（或等本体定型后由本体同步过来）。

## 7. 验证步骤

1. `dotnet publish extensions\official.nextlink\src\NextLink.csproj -c Release -r win-x64 --self-contained true -p:PublishDir=<扩展>\tools\`
   → 0 错误，`tools\NextLink.exe` 约 12 MB；
2. 用扩展内 exe 验证：`--version`、`modes` / `modes --json`、`config --workdir <tmp> --local-port 25577 --wait 45` 写/读 `config.json`、
   `join BAD --json`（退出码 2）、`config --mode ce` 后 `join <码>` 退出码 3 `mode_not_implemented`；
3. 同机双会话冒烟（临时 workdir 复制本机 `EasyTier` 缓存）：`create --port 25565 --json` → ready（邀请码 + `listenPort`）；
   `join <码> --json` → ready（`address=127.0.0.1:30002`）；TCP 连接该地址成功；`status --json` 显示 `nodeAlive:true/remotePeers:1`；
   `stop` 两端都杀干净进程树并删 `session.json`；
4. 打包：`pwsh scripts\New-OfficialNextLinkPackage.ps1 -SkipPublish` → 生成 `packages\official.nextlink-1.0.0.pclnx`，
   校验 zip 条目只含 `plugin.json` / `README.md` / `tools\*`（8 个文件）、无 `.so/.dylib/.node`、大小 ≤ 32 MB；
   解压后从解压目录跑 `tools\NextLink.exe --version` 通过；
5. 实机联机验证（双机 / 真实房间、启动器里点工具运行）由用户侧执行。

本轮实测（2026-12-19，自包含扩展版）：

- 发布 0 错误；未裁剪 37,672,928 字节 → `PublishTrimmed=partial` 后 12,306,879 字节；
- 裁剪版 `--version` / `modes` / `join BAD --json` 正常；`config --workdir <tmp> --local-port 25577 --wait 45`
  写入 `config.json`（`localPort:25577, waitSeconds:45`）并能重新读出（开启反射 JSON 开关后）；
- 用扩展 `tools\NextLink.exe`（裁剪版）跑同机双会话：`create` ready（`inviteCode 2KRYD-QVKGQ-4e053fa2`、`listenPort:30001`），
  `join` 2s ready（`address 127.0.0.1:30002`），TCP 连接 `127.0.0.1:30002` 成功，
  `status --json` 为 `running:true/processAlive:true/nodeAlive:true/remotePeers:1`，两端 `stop` 后无残留 `easytier-core`/`NextLink` 进程、无 `session.json`；
- 第一版实测结论仍有效：`--direct 127.0.0.1:<listenPort>` 实测 EasyTier 报 `10049 AddrNotAvailable`（回环直连不可用），
  应填房主局域网 / 公网 IP，已在传参协议文档注明。

## 8. 回滚方案

- 删除 `extensions/official.nextlink/` 与 `scripts/New-OfficialNextLinkPackage.ps1` 即可完全回退；
- 本体无改动，不影响任何既有代码与产物。