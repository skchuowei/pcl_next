# NextLink 传参协议（启动器接入 v1）

> 面向：想在启动器里加一个「加入 Next 大厅」按钮的第三方启动器（HMCL / PCL2 / BakaXL / Prism …）。
> 你不需要实现 EasyTier，也不需要实现 pcl-next 的大厅协议：**下载 NextLink.exe（官方扩展 `official.nextlink` 的 `.pclnx` 包内 `tools/NextLink.exe`），传一个邀请码，读一行 JSON。**
> 源码见扩展内 `src/`（`Program.cs` / `NextLinkConfig.cs` / `Link/*.cs`，联机方式目录为 `src/Link/PclLinkModes.cs`）。

## 1. 最小接入

```
NextLink.exe --join <邀请码> --json
```

- 就绪时 stdout 输出一行 JSON：`{"event":"ready","address":"127.0.0.1:25565","port":25565,...}`，退出码 `0`；
- 失败时输出：`{"event":"error","code":"...","message":"..."}`，退出码非 `0`；
- 启动器拿到 `address` 后让 Minecraft 连接它即可（相当于多人游戏「直接连接」）；
- 联机核心（EasyTier 与准入网关隧道）留在后台运行，关闭 NextLink 进程不影响；结束用 `NextLink.exe stop`。

不想解析 stdout 的启动器可以加 `--ready-file <路径>`：就绪时把同一条 `ready` 事件写进该文件（原子写：先写临时内容再替换）。

## 2. 命令一览

| 命令 | 说明 |
|---|---|
| `NextLink join <邀请码> [选项]` | 加入大厅；就绪后输出 ready 并退出进程（核心留后台） |
| `NextLink create --port <端口> [选项]` | 创建大厅（房主），输出邀请码 |
| `NextLink status [--json]` | 查看当前会话与连接地址 |
| `NextLink stop [--json]` | 停止当前会话（EasyTier + 网关隧道） |
| `NextLink modes [--json]` | 列出联机方式与功能完成度 |
| `NextLink config [选项]` | 查看 / 设置默认联机方式 |
| `NextLink`（无参数） | 交互菜单：加入 / 创建 / 设置联机方式 / 状态 / 停止 |

选项：

| 选项 | 适用 | 说明 |
|---|---|---|
| `--mode <next\|ce\|terracotta>` | join / create | 联机方式；不传取 `config.json`，首次为 `next` |
| `--port <1-65535>` | join / create | 房主侧 MC 端口。加入时可不填：NextLink / PCL.Cli 房主从其主机名（`pclcli-host-<端口>`）自动取端口，pcl-next GUI 房主由大厅协议告知；create 时默认 25565 |
| `--local-port <1-65535>` | join | 本地监听端口，默认 25565；被占用时自动顺延并在 `port` 字段给出实际值 |
| `--direct <ip:port>` | join | 直连兜底：公共节点不可达时直连房主，端口填 create 输出里的 `listenPort`（房主的 EasyTier 监听端口），IP 填房主的局域网 / 公网 IP；**不要填 `127.0.0.1`**（实测 EasyTier 对回环直连报 `10049 AddrNotAvailable`） |
| `--wait <秒>` | join / create | 等待超时（join 默认 60，create 默认 20） |
| `--workdir <目录>` | 全部 | 数据目录，默认 `%APPDATA%\PCL`（与 pcl-next 共用 EasyTier 安装） |
| `--ready-file <路径>` | join / create | 就绪时写入 ready 事件 JSON |
| `--json` | 全部 | 机器可读输出（NDJSON，一行一个事件） |
| `--overlay-ip <ip>` / `--peer <url>` / `--protocol tcp\|udp` | 高级 | 覆盖房主 overlay 地址 / 追加 EasyTier 节点 / 协议偏好 |
| `--name` `--secret` `--prefix` | create | 自定义邀请码三段（5 位 / 5 位 / 8 位十六进制） |

## 3. 事件（stdout，NDJSON）

每行一个 JSON 对象，`event` 字段区分类型。

### `status`（过程信息，可忽略）

```json
{"event":"status","message":"正在加入大厅……"}
```

### `ready`（join）

```json
{
  "event": "ready",
  "command": "join",
  "mode": "next",
  "address": "127.0.0.1:25565",
  "host": "127.0.0.1",
  "port": 25565,
  "remotePort": 25565,
  "network": "pclnext-ABCDE",
  "inviteCode": "XXXXX-XXXXX-xxxxxxxx",
  "gate": true,
  "startedAt": "2026-12-19 21:30:00"
}
```

| 字段 | 含义 |
|---|---|
| `address` | **启动器要用的连接地址**（`host:port`） |
| `host` / `port` | 同上，拆开给 |
| `remotePort` | 房主侧 MC 端口 |
| `gate` | 是否走了准入网关隧道 |
| `network` / `inviteCode` | 网络名与邀请码（展示 / 日志用） |

### `ready`（create）

```json
{
  "event": "ready",
  "command": "create",
  "mode": "next",
  "inviteCode": "XXXXX-XXXXX-xxxxxxxx",
  "network": "pclnext-XXXXX",
  "host": "10.114.114.114",
  "port": 25565,
  "address": "10.114.114.114:25565",
  "listenPort": 30001,
  "startedAt": "2026-12-19 21:30:00"
}
```

| 字段 | 含义 |
|---|---|
| `listenPort` | 房主 EasyTier 的监听端口（房主本机端口）；公共节点不可达时加入者用它做 `--direct <房主公网/局域网IP>:<listenPort>` |

### `error`

```json
{"event":"error","code":"timeout","message":"联机模块 60s 内没有连上房主……"}
```

| `code` | 含义 | 退出码 |
|---|---|---|
| `bad_argument` | 参数 / 邀请码 / 端口不合法 | 2 |
| `mode_not_implemented` | 选了尚未实现的联机方式（如 `ce` / `terracotta`） | 3 |
| `timeout` | 等待房主超时 | 4 |
| `link_failed` | 联机模块启动失败（端口占用、已有会话等） | 5 |
| `cancelled` | 用户 Ctrl+C | 6 |
| `internal` | 其它异常 | 1 |

成功退出码 `0`。

其它约定：

- `join` / `create` 失败（超时、取消、握手失败）时会自动停掉本次拉起的联机核心并删除会话状态，不留残留进程占端口；
- NextLink 退出后 stdout 管道会正常 EOF（后台联机核心不会占住启动器的管道句柄），`ReadToEnd` 一类整段读取用法可以放心用。

## 4. 联机方式与功能完成度

`NextLink modes --json` 的 `modes` 数组即下表（`completion` / `percent` / `implemented` 字段）：

| id | 名称 | 完成度 | 说明 |
|---|---|---|---|
| `next` | Next 大厅 | 已完成 100% | EasyTier 公共节点 + 大厅握手 + 准入网关；加入 / 创建均可用 |
| `ce` | PCL2-CE 大厅 | 未实现 0% | 选中后 `join` / `create` 返回 `mode_not_implemented` |
| `terracotta` | 陶瓦大厅 | 未实现 0% | 同上 |

`NextLink config --mode <id>` 可以设置默认联机方式（写 `%APPDATA%\PCL\NextLink\config.json`），即使该方式未实现也允许设置，但使用时会被拒绝并说明完成度。

## 5. 接入示例

PowerShell（`$exe` 换成本机实际路径：扩展装好后在 `<启动器目录>\PCL\Extensions\official.nextlink\tools\NextLink.exe`）：

```powershell
$exe = "$env:APPDATA\PCL\NextLink\NextLink.exe"   # 或扩展目录 tools\NextLink.exe
$out = & $exe --join $code --json
$ready = $out | Where-Object { $_ -like '*"event":"ready"*' } | ConvertFrom-Json
if ($LASTEXITCODE -eq 0) { "连接：$($ready.address)" } else { "失败：$out" }
```

C#（关键部分）：

```csharp
var psi = new ProcessStartInfo(nextLinkPath, $"--join {code} --json --ready-file {tmpFile}")
{
    RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
};
// 读 stdout 直到出现 "event":"ready" 或 "error"，或轮询 tmpFile；拿到 address 后启动 Minecraft 直连该地址
```

## 6. 兼容性承诺

- 协议版本 `v1`：已有字段不删不改名；新增字段忽略即可。
- `NextLink --version` 输出 `NextLink <版本>（协议 v1，EasyTier 2.6.4）`。