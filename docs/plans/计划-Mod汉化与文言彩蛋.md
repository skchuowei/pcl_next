# 计划：Mod 汉化与文言文彩蛋（Windows 线）

> 制定日期：2026-12-06　工作区：`PCL_NEXT_Windows`　分支：`dev-Windows`　代号：`dev`
> 适用平台：Windows 线（`net10.0-windows` / WPF），不涉及 Linux / Android 仓库。

---

## 0. 一句话目标

给实例新增「Mod 汉化」页：扫描 `mods` 下每个 jar 里的英文语言文件（`lang/en_us.json`、旧版 `lang/en_US.lang`），用在线机器翻译逐条生成 `zh_cn.json` / `zh_CN.lang` 并**写回原 jar**；写回前自动备份原 jar，已有 `zh_cn` 的 Mod 默认跳过（保护人工汉化）。

同时加一个彩蛋：在汉化页里连点 `§` 五次，出现「文言文·简体」模式，把 MC 本体与 Mod 的 `lzh.json`（1.17+ 的文言文，繁体汉字）逐条繁转简后写为 `zh_cn.json`，让游戏用「简体文言文」当中文界面。

> **命名修正（必须先说清）**：Minecraft 的简体中文语言代码是 **`zh_cn`**，不是 `zh_ch`。
> `zh_ch` 不是合法 locale，写进 jar 也不会被游戏加载。因此本功能固定生成 `zh_cn.json` / `zh_CN.lang`，
> 不生成 `zh_ch`；对外文案统一写「简体中文（zh_cn）」。

---

## 1. 验收标准（可机械核对）

1. **扫描**
   - 能识别 `assets/<任意命名空间>/lang/en_us.json`；
   - 能识别嵌套资源树（如 TACZ 的 `assets/tacz/custom/.../assets/tacz/lang/en_us.json`）；
   - 能识别旧版 `en_US.lang`；
   - 能标记「已有 zh_cn」「含 lzh」「语言条数」；
   - `.jar.disabled` 默认不处理。
2. **翻译**
   - 英文语言文件中的可翻译值全部有中文结果（无法翻译时保留英文并计入“跳过”，不能静默丢键）；
   - 占位符（`%s`、`%1$s`、`%d`、`%%`）数量与类型不变，不一致的条目不写坏内容；
   - 已是中文、纯符号/数字、带 `§` 颜色码的值不翻译；
   - 相同英文串在不同 Mod 里得到相同中文（全局翻译记忆 + 原版词表 + 内置术语表）。
3. **写回**
   - 每个被修改的 jar 在 `<实例>/PCL/ModLangBackup/<时间戳>/` 留有原文件；
   - 写回后 jar 仍可正常解压/读取，原有条目一个不少；
   - 重复执行幂等：已有 `zh_cn` 默认跳过。
4. **UI**
   - 实例左侧导航新增「Mod 汉化」一项（仅可装 Mod 的实例显示）；
   - Mod 管理页工具栏新增「汉化」按钮，点击直达该页；
   - 页面展示：当前实例、Mod 总数、含语言文件数、已有中文数、待汉化数、含文言数、逐 Mod 状态列表；
   - 开始后进入任务管理器后台执行，不弹模态进度框；汉化期间「启动游戏」按钮不可按；
   - 先整理全部词条为可编辑对照表，再统一去重翻译；支持按当前对照表重新打包 jar；结束有结果提示与备份路径。
5. **彩蛋**
   - `§` 连点 5 次才出现「文言文彩蛋」卡片（有二次确认）；
   - 能处理 Mod 内 `lzh.json`；能探测 MC 本体客户端 jar 内的 `assets/minecraft/lang/lzh.json`；
   - 找不到本体文言文件时明确提示，不假装成功；
   - 所有被改 jar 均有备份，可用备份还原。
6. **回归**
   - `PCL.Download.Tests` 新增 `ModLangTests` 全绿；
   - `.\scripts\Build.ps1 -Channel Dev -Rid win-x64` 0 错误；
   - 用真实 Mod 的**临时副本**冒烟（不修改 `PCL_next游戏测试目录`）。

---

## 2. 前置条件与阻塞项

| 项 | 状态 |
|---|---|
| 翻译通道 | 已实测：Bing 网页翻译 `cn.bing.com/ttranslatev3` 可用（支持 `\u241E` 分隔批量、2388 字符一次通过、占位符保留）；MyMemory 免费 API 可用（配额小，作降级） |
| API Key | 不需要；不引入第三方包（`PCL.Download` 保持零依赖，`System.Text.Json` 为 BCL） |
| 用户环境 | 只读；冒烟全部在 `%TEMP%` 副本中进行 |
| 阻塞项 | 无。Bing 为非官方网页通道，存在随时失效风险，已在设计上做「Bing → MyMemory → 保留英文并报告」三级降级 |

---

## 3. 现状分析

- 全仓无汉化/翻译模块：`Grep 汉化|Translate|zh_cn|lzh` 只命中资源搜索、语言常量与上游注释。
- 实例 Mod 目录：`Instance.PathIndie + "mods"`（版本隔离时 `PathIndie` 就是版本文件夹）。
- 实测 `PCL_next游戏测试目录` 的 143 个 Mod：
  - 93 个含语言文件，绝大多数为 `en_us.json`；
  - `zume` 同时含旧版 `en_us.lang`；
  - `tacz` 存在嵌套 `assets/.../assets/tacz/lang/*`；
  - 6 个 jar 带 `lzh.json`（cloth-config、Controlling、oculus、Searchables、sophisticatedbackpacks、sophisticatedcore）；
  - 不少 jar 已有 `zh_cn.json`，默认必须跳过，避免用机器翻译覆盖人工汉化。
- MC 本体语言文件：本机 26.3/NeoForge 安装的客户端 jar 只含 `en_us.json`；`libraries/net/minecraft/client` 的拆分 jar 也不含 `lzh`。因此彩蛋对本体采用候选探测（版本 jar → `libraries/net/minecraft/client` → `versions/**`），找不到就明确提示。
- 页面基础设施：
  - `PageInstanceLeft` 目前 7 个 `MyListItem`（Tag 0–7）；
  - `FormMain.PageSubType` 的实例子页枚举到 `InstanceBackup = 6`；
  - `PageInstanceMod` 工具栏 5 列，现有 4 个按钮；
  - 长任务范式：`ModLoader.LoaderCombo + ModMain.MyMsgProgress + MyMsgProgressHandle.Report/Finish`（见 `PageInstanceBackup`）。

---

## 4. 改动文件清单

### 4.1 新增

| 文件 | 作用 |
|---|---|
| `PCL.Download/ModLang/ModLangModels.cs` | 扫描结果模型、补丁模型、选项枚举，以及 JSON / `.lang` 读写、可翻译判定、占位符校验（`ModLangDocument`） |
| `PCL.Download/ModLang/ModLangScanner.cs` | 打开 jar、匹配 `lang/en_us.*` / `lzh.*`、计算目标路径 |
| `PCL.Download/ModLang/ModLangApplier.cs` | 备份 → 临时副本 → 写入 → 校验 → 原子替换；失败回滚 |
| `PCL.Download/ModLang/ModLangWenyan.cs` | `lzh.json` → `zh_cn.json` 补丁（繁转简由回调注入） |
| `PCL.Download.Tests/ModLangTests.cs` | 扫描/读写/占位符/写回备份/文言转换的 xUnit 用例 |
| `pcl-next/Modules/Minecraft/ModLangService.cs` | GUI 侧服务：翻译通道（Bing/MyMemory）、缓存、原版词表、实例级流程 |
| `pcl-next/Modules/Minecraft/ModLangSession.cs` | 可编辑翻译会话：`ModLangEntry`（Mod / Key / 英文 / 中文双向绑定）与 `ModLangSession`（实例、选项、Mod、词条、失败） |
| `pcl-next/Pages/PageInstance/PageInstanceModLang.xaml(.cs)` | 「Mod 汉化」页面（选项、扫描列表、对照表、后台任务、重打包、彩蛋） |
| `docs/plans/计划-Mod汉化与文言彩蛋.md` | 本文 |

### 4.2 修改

| 文件 | 改动 |
|---|---|
| `pcl-next/Pages/PageInstance/PageInstanceLeft.xaml(.cs)` | 新增 `ItemModLang`（Tag=8）；`PageGet` / `Refresh` / 可见性逻辑 |
| `pcl-next/Pages/PageInstance/PageInstanceMod.xaml(.cs)` | 工具栏第 5 列新增「汉化」按钮，点击跳转 |
| `pcl-next/FormMain.xaml.cs` | `PageSubType` 新增 `InstanceModLang = 8` |
| `pcl-next/Modules/ModMain.cs` | 新增 `FrmInstanceModLang` 页面缓存字段 |
| `pcl-next/Pages/PageLaunch/PageLaunchLeft.xaml.cs` | 订阅 `ModLangService.BusyChanged`；汉化任务期间禁用「启动游戏」并改文案为「Mod 汉化中」 |

### 4.3 明确不做

- 不内置、不分发 CFPA 等第三方汉化包（避免 CC BY-NC-SA 义务与体积膨胀）；
- 不做术语库管理、批量导入/导出或翻译记忆编辑；首版只做逐条对照表编辑 + 内置术语表；
- 不改 Mod 逻辑；Mod 写回 jar，MC 本体彩蛋生成资源包并尝试自动启用（不直接改本体 jar）；
- 不处理 `.jar.disabled`、不处理存档/数据包/光影包；
- 不做 Linux / Android 线；
- 不改配色、主题、侧栏底色等视觉资源（遵循 AGENTS §十一）；
- 不新增工程、不改 `PCL.Cli` 命令。

---

## 5. 改动要点

### 5.1 PCL.Download：纯内核、可测试

**匹配规则**

- 语言文件：任意 `.../lang/en_us.json`（大小写不敏感），以及 `.../lang/en_US.lang`。
- 目标路径：
  - JSON → 同目录 `zh_cn.json`；
  - legacy → 同目录 `zh_CN.lang`。
- 文言文件：任意 `.../lang/lzh.json`，目标同目录 `zh_cn.json`。
- 一个 jar 可能有多个 `lang` 目录（TACZ），逐个生成目标，不合并。
- 同一路径重复条目：读取时取「解压后长度最大」的一条。

**JSON / legacy 读写**

- JSON 用 `JsonNode.Parse`，只处理字符串值；`JsonObject` 保持原始键顺序。
- 输出 `WriteIndented = true`、`JavaScriptEncoder.UnsafeRelaxedJsonEscaping`、UTF-8 无 BOM、末尾换行。
- legacy `.lang`：`key=value`，忽略 `#` 注释；输出同样格式。
- 可翻译判定：非空、含 ASCII 字母、不含 CJK、不含 `§`、不是纯占位符/数字。
- 占位符提取：`%(?:\d+\$)?[sdf]`、`%%`；比较「类型 + 位置」多重集。不一致则本条保留英文并计入 `SkippedPlaceholder`。

**写回（ModLangApplier）**

1. 在 `<实例>/PCL/ModLangBackup/<yyyyMMdd-HHmmss>/mods/` 备份原 jar；
2. 复制原 jar 为同目录 `*.modlang.tmp`；
3. 在临时副本上用 `ZipArchiveMode.Update` 删除同名目标条目（大小写不敏感）并写入新条目；
4. 重新以只读打开临时副本，断言目标条目存在且可读；
5. `File.Replace` 原子替换；跨卷等情况回退为 `File.Copy(..., overwrite: true)`；
6. 任一步失败：删除临时文件、用备份覆盖回原 jar，返回失败原因。
7. 写 `README.txt` 到备份根目录，说明「按原相对路径覆盖回来即可还原」。

**文言转换（ModLangWenyan）**

- 读取 `lzh.json`，对每个值调用注入的 `Func<string,string> toSimplified`（GUI 注入 `Strings.StrConv(..., VbStrConv.SimplifiedChinese)`）。
- 目标路径 `zh_cn.json`；若原 jar 已有 `zh_cn.json`，同样走备份 + 覆盖（彩蛋本来就要替换中文界面）。
- 找不到本体 `lzh` 时由 GUI 报「未找到，不处理」。

### 5.2 GUI：翻译服务

- **通道**
  - `Bing`：先 GET `https://cn.bing.com/translator`，正则取 `params_AbusePreventionHelper=[key,"token"]`；POST 表单到 `/ttranslatev3`，`to=zh-Hans`；批量用 `\n\u241E\n` 拼接，首选 **12 条 / 900 字符**（降批减少分隔符丢失）；返回条数不符时先按换行兜底，再二分降级。token 缓存 8 分钟，403/解析失败时刷新一次。
  - `MyMemory`：GET `api.mymemory.translated.net/get`，单次 **8 条 / 350 字符**；响应 `quotaFinished=true` 时停止并报告。
  - 顺序：`Auto = Bing → MyMemory`；任一通道失败自动降级；全部失败则该 Mod 标记失败、继续下一个。
- **缓存**：`ModBase.PathTemp + "Cache\ModLangCache.json"`，键为英文原文、值为中文；每处理完一个 Mod 落盘（临时文件 + 替换）。缓存命中直接复用，保证「统一」。
- **原版词表**：若能在候选 jar 中找到 `assets/minecraft/lang/en_us.json` + `zh_cn.json`，把「英文值 → 中文值」作为高优先级精确匹配种子（只在内存，不落盘）。
- **内置术语表**：约 40–60 条，仅做**整串精确匹配**（如 `Creeper → 苦力怕`、`Durability → 耐久度`、`Ancient Debris → 远古残骸`），不做子串替换，避免把句子改坏。
- **超时/取消**：每个请求 25s；`CancellationToken` 在每批请求前检查；任务取消后停止写盘。
- **进度**：收集阶段按 jar 汇报 `0~12%`；统一翻译按批汇报 `12%~94%`，结束时 `100%`；重打包按 Mod 汇报。全部走任务管理器。
- **多线程**：英文按全局去重，分 `2–4` 组（`ProcessorCount / 2`，上限 4）并行；每组独立翻译链，共享线程安全缓存；对照结果只回写 `ModLangEntry.Chinese`。

### 5.3 UI

- **左侧导航**：`ItemModLang`（Tag=8，Title「Mod 汉化」，Material translate 图标）；仅 `Instance.Modable` 时显示。
- **Mod 管理页**：工具栏第 5 列「汉化」→ `ModMain.FrmInstanceLeft.ItemModLang.Checked = true`。
- **页面结构**
  1. 顶部卡片：实例名、说明、风险提示；
  2. 扫描结果卡片：统计、`重新扫描` / `整理并统一翻译` / `按当前译文重新打包 jar` / `打开备份文件夹`、`覆盖已有 zh_cn` 复选框、Mod 状态列表（只列含语言文件的 Mod，其余汇总）；
  3. 翻译对照表：虚拟化 `ListBox`，每行显示 Mod、语言键、英文原文与可编辑中文；修改即时写回 `ModLangEntry.Chinese`；
  4. 彩蛋：右下角半透明 `§`，连点 5 次展开「文言文彩蛋」卡片（说明 + 二次确认按钮）。
- **执行**：按钮在 UI 线程做二次确认，实际收集/翻译/重打包放到 `ModLoader.LoaderTask` + `LoaderCombo`，由 `ModLoader.LoaderTaskbarAdd` 进入任务管理器；**不再使用 `MyMsgProgress` 模态框**。任务运行期间 `ModLangService.IsBusy=true`，启动页「启动游戏」按钮禁用并显示「Mod 汉化中」；任务结束/取消/失败后恢复。PC 端网络请求由任务线程发起，可取消。
- **刷新**：页面 `Loaded` 时重新扫描当前实例，避免跨实例残留旧列表。

### 5.4 调用链

```
PageInstanceMod.BtnModLang
  → PageInstanceLeft.ItemModLang.Checked = true
  → PageInstanceLeft.PageChange(InstanceModLang)
  → PageInstanceModLang.Loaded
  → ModLangService.Scan(instance)
  → BtnStart → RunBackgroundTask（LoaderTask + LoaderCombo → 任务管理器）
      → ModLangService.CollectSession(...)   仅整理全部词条，不写 jar
      → ModLangService.TranslateSession(...) 全局去重、多线程翻译，只回写对照表
  → ShowSession → 用户逐条修改 Chinese
  → BtnRepack → RunBackgroundTask
      → ModLangService.ApplySession(...)     按当前对照表备份并重新打包 jar
  → 结果提示 + 刷新列表
```

---

## 6. 回归影响面

- 只新增页面、按钮与内核文件；不改现有页面业务逻辑。
- `PageSubType` 新增 8，不影响既有 0–7 的数值与 switch 分支。
- `PCL.Download` 新增 `ModLang` 命名空间，纯 BCL，无 WPF/第三方引用，`PclIsGuiFree` 护栏可通过。
- 风险与对策：
  - 写坏 jar → 临时副本 + 备份 + 失败回滚；
  - 翻译通道失效 → 三级降级 + 明确失败提示；
  - 覆盖人工汉化 → 默认跳过已有 `zh_cn`，覆盖需显式勾选；
  - 长任务卡界面 → 任务管理器后台任务 + 可取消；汉化期间禁用启动；
  - 翻译通道批量串行过慢 → 全局去重 + 2–4 组并行 + 线程安全缓存 + 按批进度；
  - 本体 jar 被多实例共享 → 彩蛋二次确认，并提示「会影响所有使用该版本的实例」。

---

## 7. 验证步骤

1. **内核单测**
   ```powershell
   dotnet test PCL.Download.Tests/PCL.Download.Tests.csproj -c Release -r win-x64
   ```
   覆盖：扫描（普通/嵌套/legacy/已有 zh_cn/lzh）、JSON 读写、占位符校验、写回与备份、文言转换（用假转换器）。
2. **GUI 构建**
   ```powershell
   .\scripts\Build.ps1 -Channel Dev -Rid win-x64
   ```
   判定：0 错误；产物落 `pcl-next\bin-net10\Dev\<版本>-<构建号>\win-x64\`。
3. **真实 jar 冒烟（副本）**
   - 复制 3 个 jar 到 `%TEMP%\pcl-modlang-test\mods\`：
     - 已有 `zh_cn` 的（如 `catalogue-forge-1.20.1-1.8.0.jar`，应跳过）；
     - 无 `zh_cn` 的（如 `chunksfadein-1.0.7-1.20.1.jar`，应生成）；
     - 带 `lzh` 的（如 `cloth-config-11.1.136-forge.jar`，彩蛋应生成简体文言）。
   - 用临时控制台/测试代码调用 `PCL.Download` 的扫描/写回 API，断言：
     - `zh_cn.json` 存在且 JSON 可解析；
     - 键集合与原 `en_us.json` 一致；
     - 抽样 10 条中文非空；
     - 占位符统计一致；
     - 备份文件与原 jar 字节一致。
4. **UI 冒烟**
   - 启动构建产物，选「Zombie Invade 100 Days」→ Mod 管理 → 汉化；
   - 扫描计数与实际一致；开始后进度可走到 100%；结束后列表状态更新；
   - 检查 `PCL\ModLangBackup\<时间戳>\` 与日志 `Log1.txt` 无 Error；
   - 彩蛋：连点 `§` 5 次 → 生成简体文言；抽查 `cloth-config` 的 `zh_cn.json` 为简体；
   - 结束后用备份还原测试副本，确认可回滚。
5. **现场清理**
   - 删除 `%TEMP%` 测试目录；
   - 不修改 `PCL_next游戏测试目录` 任何文件；
   - `git status` 只包含本轮文件。

---

## 8. 回滚方案

- **代码**：`git revert` 本轮提交即可；新增文件随提交删除，不触碰既有模块。
- **用户数据**：页面提供「打开备份文件夹」；按 `mods/<原文件名>` 覆盖回 jar 即恢复。备份目录永久保留，不自动清理。
- **语义兼容**：`zh_cn.json` 是 MC 标准语言文件，卸载本功能后游戏仍可正常读取；不会写入自定义格式。
- **异常保留**：若翻译中断，已完成的 Mod 保持已汉化状态（每 Mod 独立写回），未完成的保持原样；不出现半写 jar。

---

## 9. 合规边界

- 翻译结果由第三方在线服务实时生成，**不内置、不分发** CFPA / i18nUpdateMod 等第三方汉化包，避免 CC BY-NC-SA 等许可义务。
- Bing 网页通道为非官方接口，仅在本机按需调用、限速并缓存；失效自动降级 MyMemory；页面注明「机器翻译，仅供个人使用，建议先备份」。
- 写回会改变 Mod 文件哈希，可能影响服务器完整性校验；默认跳过已有汉化，覆盖需显式勾选，风险提示常驻页面。
- 不修改 MC 本体 jar，除非用户主动触发彩蛋并二次确认；本体 jar 备份同样保留。

---

## 10. 落地记录（2026-12-06）

- **内核**：`PCL.Download/ModLang` 4 个文件 + `ModLangDocument`；`ModLangTests` 22 个用例全绿。
- **GUI**：`ModLangTranslators.cs`、`ModLangService.cs`、`PageInstanceModLang.xaml(.cs)` 及导航接线完成。
- **构建**：`.\scripts\Build.ps1 -Channel Dev -Rid win-x64` 0 错误；产物落 `pcl-next\bin-net10\Dev\2.101.0.1-4.78\win-x64\`（提交后干净构建，构建标识不含 `.dirty`）。
- **页面实例化冒烟**：STA 线程加载 `PCL.Application` 资源后构造 `PageInstanceModLang` 与 `PageInstanceLeft`，`PAGE OK` / `LEFT OK`。
- **真实实例扫描**：`Zombie Invade 100 Days` → 143 个 jar、93 个含语言文件，与人工统计一致。
- **真实翻译冒烟**：`%TEMP%` 副本中的 `chunksfadein`，Bing 通道 25/25 条全部翻译、0 条占位符失配，`zh_cn.json` 键集合与原文件一致并写回；备份 jar 与原文件 SHA256 一致。
- **文言冒烟**：`%TEMP%` 副本中的 `cloth-config`，`lzh.json` → `zh_cn.json` 转换 48 条、失败 0；抽查 `儲存並離開` → `储存并离开`。本机测试实例无本体 `lzh.json`，页面会明确提示“未找到”。
- **代码页修正**：.NET 10 下 `Strings.StrConv` 需要 `Encoding.RegisterProvider(CodePagesEncodingProvider.Instance)`（GB2312/936），否则会抛“系统不支持简体中文区域”，`BuildPatch` 会静默保留繁体。已在 `ModLangService` 静态构造中注册，并加启动自检。
- **导航顺序修正**：`PageInstanceLeft` 的 `PanItem.Children[(int)SubType]` 依赖子项顺序，`ItemModLang` 必须排在第 9 位（索引 8 / Tag 8），已置于 `ItemPreserve` 之后。
- **本体探测修正**：`FindVanillaJarWithLzh` 只扫各版本文件夹顶层的版本 jar，不递归进 `mods/`，避免把带 `lzh.json` 的 Mod 误认成 MC 本体二次写回；真实实例实测返回 `NULL`。
- **未做**：未在真实窗口内逐按钮点击（用户已有 PCL Next 实例在运行，避免干扰）；页面 XAML、导航构造与服务调用均已分别验证。

---

## 11. 第二轮改造（2026-12-06，后台任务 / 对照表 / 多线程 / 重打包）

### 11.1 新需求与实现

1. **后台任务化**：新增 `ModLangSession.cs`；`PageInstanceModLang` 改用 `ModLoader.LoaderTask<bool,bool>` + `LoaderCombo<bool>`，由 `LoaderTaskbarAdd` 进任务管理器；删除 `MyMsgProgress` 调用，不再模态阻塞。
2. **启动按钮门禁**：`ModLangService` 新增 `IsBusy` / `BusyChanged` / `SetBusy`；`PageLaunchLeft` 订阅事件，`RefreshButtonsUI()` 的 `ExitRefresh` 后统一处理 busy：`CurrentState == 3` 时按钮显示「Mod 汉化中」并禁用，任务结束/取消/失败后恢复「启动游戏」。`LaunchButtonClick()` 入口也做二次拦截。
3. **先整理后翻译**：`CollectSession` 只扫描并整理所有待译词条（按 target 是否存在、`OverwriteExisting`、`IncludeDisabled` 过滤），不翻译不写 jar；`TranslateSession` 再按英文全局去重后统一翻译；`ApplySession` 只按当前对照表重新打包。
4. **多线程**：翻译按 `2–4` 组并行（`ProcessorCount / 2`，上限 4），每组独立 `ModLangTranslatorChain`；`ModLangCache` 加锁成为线程安全缓存；结果只回写 `ModLangEntry.Chinese`。
5. **对照表 UI**：新增 `CardPreview` / `ListPreview` / `LabPreviewSummary`，虚拟化 `ListBox` 每行 Mod、Key、English 与可编辑 `TextBox`（`Chinese` 双向绑定）；修改只保存在当前页面。
6. **按当前译文重新打包**：`BtnRepack` → `ApplySession`，按当前 `session.Entries`（含用户修改）重新生成 `zh_cn` 并备份写回；未填译文保留英文。
7. **进度可见**：收集 `0–12%`，统一翻译按批 `12–94%`，结束 `100%`；重打包按 Mod 汇报。
8. **批量稳定性**：Bing 降到 `12 条 / 900 字符`，MyMemory `8 条 / 350 字符`；返回条数不符时先按换行兜底，再二分降级，避免单批过大导致 14k 词条逐条重试。
9. **MC 本体文言**：新增 `FindVanillaSource` / `FindVanillaAssetSource` / `ApplyVanillaAsset` / `WriteResourcePack` / `TryEnableResourcePack`；1.20.1 从 `assets/indexes/5.json` + `assets/objects` 读取 `lzh` / `zh_cn`，生成 `resourcepacks/PCL_ModLang_Vanilla.zip` 并尝试写入 `options.txt`（先备份）。

### 11.2 当前构建与验证状态

- 最新可编译构建：`2.101.0.1-4.89`（提交后干净构建；`dotnet build pcl-next.csproj -c Release -r win-x64 --self-contained -p:PclChannel=Dev`，0 错误；多文件构建）。
- 已观察：任务管理器出现「Mod 汉化：整理并翻译」，启动页按钮变「Mod 汉化中」且禁用；任务管理器取消后按钮恢复「启动游戏」。
- **未完成**：真实实例 93 个 jar / 约 14k 条词条的完整网络翻译未跑完（已取消）；对照表编辑后重打包、MC 本体资源包实机加载仍待用户测试。
- 本轮未再运行单元测试/UI 测试，按用户指示交由用户测试。

