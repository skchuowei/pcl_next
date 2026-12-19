# pcl-next 官方紧急补丁通道（official.hotfix）

本目录是官方紧急 / 小补丁扩展的**发布源**：

- `index.json`：官方补丁索引，启动器启动后在后台读取，按自身 `VersionCode` 自动选择对应通道的扩展包并安装 / 更新；
- `packages/`：预打包的 `.pclnx` 扩展包（`index.json` 里的 `url` 用相对路径指向这里）；
- `../official.hotfix.mc2shell/`：首个官方补丁扩展的源码目录（清单 + 补丁 jar）。

默认索引地址（启动器内置常量 `OfficialHotfixManager.DefaultIndexUrl`）：

```
https://raw.githubusercontent.com/skchuowei/pcl_next/refs/heads/dev-Windows/extensions/official.hotfix/index.json
```

## 索引字段

| 字段 | 说明 |
|---|---|
| `schema` | 固定为 1 |
| `minSupportedNextVersionCode` | 低于此 `VersionCode` 的 Next 被宣布「补丁更新支持终止」：不再接收补丁插件更新（已有扩展不卸载），启动器本身更新不受影响；0 表示不设下限 |
| `supportEndedMessage` | EOL 时在扩展页与日志里显示的提示 |
| `patches[].id` / `extensionId` | 补丁标识与对应扩展包 id |
| `patches[].channels[]` | 按 Next 版本区间划分的扩展版本通道 |
| `channels[].nextMinVersionCode` / `nextMaxVersionCode` | 覆盖的 Next `VersionCode` 区间（含端点，0 为无界）；同一补丁多个通道重叠时取 `extensionVersion` 最高者 |
| `channels[].extensionVersion` | 该通道应安装的扩展版本（必须与包内 `plugin.json` 的 `version` 一致） |
| `channels[].url` | 扩展包地址：http(s) 绝对地址，或相对 `index.json` 位置的路径 |
| `channels[].sha256` / `size` | 包校验信息；不匹配会拒绝安装 |
| `channels[].minMinecraft` / `maxMinecraft` | 仅展示用，说明补丁影响的 Minecraft 版本范围 |

## 常见操作

### 发布一个新补丁 / 新扩展版本

1. 在 `extensions/official.hotfix.<名>/` 准备扩展源码（`plugin.json` + `README.md` + `lib/`）；
   版本号写进 `plugin.json` 的 `version`，并按 Next 版本区间写好 `hotfix.minNextVersionCode` / `maxNextVersionCode`；
2. 打包并拿到 sha256 / size：

   ```powershell
   pwsh scripts\New-OfficialHotfixPackage.ps1 -ExtensionDir extensions\official.hotfix.mc2shell
   ```

   脚本会在 `extensions/official.hotfix/packages/` 生成 `<id>-<version>.pclnx` 并打印 sha256 / size；
3. 在 `index.json` 的对应补丁 `channels` 里新增（或替换）通道，填好版本区间、`url`、`sha256`、`size`；
4. 提交并推送到 `dev-Windows` 分支后生效。

### 宣布某旧 Next 版本终止补丁更新支持

把 `index.json` 的 `minSupportedNextVersionCode` 调到新阈值（例如 `101100000`）并更新 `supportEndedMessage`。
低于阈值的 Next 启动后只会显示「补丁更新支持已终止」，不会下载/更新补丁扩展；启动器自动更新不受影响。
升级到受支持版本后，启动器会按新版本号重新选择对应通道并自动安装。

### 为不同 Next 版本准备不同插件版本

在同一个补丁下添加多条 `channels`，让它们的 `nextMinVersionCode` / `nextMaxVersionCode` 不重叠（或允许重叠，
选择最高 `extensionVersion`），每个通道指向各自版本的 `.pclnx` 包即可。Next 只认自己 `VersionCode` 命中的通道。

### 扩展市场展示

扩展市场页（下载 → 扩展）会把本索引聚合为**单一「官方补丁扩展」条目**（id `official.hotfix`，来源「官方」）：

- 本索引 `patches[]` 里的全部修复都归入这个扩展，一个版本可能包含多个修复；市场不再逐个修复单独上架；
- 条目安装由 Next 按当前自身 `VersionCode` 重新读取本索引，自动选择并安装 / 更新所有适用修复包；
  详情页会列出「包含修复」与「Next 将自动选择并安装」的版本；
- 当前 Next 被宣布补丁更新支持终止（EOL）或没有适用通道时，条目仍会展示，但标记为不可安装并写明原因；
- 启动后的自动检查/更新照常独立运行，市场安装不会绕开包级 sha256 校验。

### 本地自检

在不改默认地址的前提下，可用环境变量 `PCL_HOTFIX_INDEX` 指向本地 `index.json`（相对 `url` 会按本地目录解析）：

```powershell
$env:PCL_HOTFIX_INDEX = 'D:\bing\MC\pcl_x\PCL_NEXT_Windows\extensions\official.hotfix\index.json'
pcl-next.exe --hotfix-test $env:PCL_HOTFIX_INDEX
# 报告写到 exe 同目录的 PCL\hotfix-test.txt
```

同一环境变量也会被扩展市场读取：`pcl-next.exe --ext-install-test` 会优先验证官方补丁条目
（下载 → sha256 校验 → ExtStore 安装 → 卸载清理），报告写到 `PCL\ext-install-test.txt`。

注意：`--hotfix-test` 会在**当前 exe 所在目录**的 `PCL\Extensions` 里真实安装扩展，建议把编译产物复制到临时目录后再运行自检。