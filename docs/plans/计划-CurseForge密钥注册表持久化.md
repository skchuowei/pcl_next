# 计划：CurseForge API Key 首次引导 + 注册表持久化

> 状态：已实施（2026-11-22）。适用仓库：`PCL_NEXT_Windows`，分支 `dev-Windows`。
> 相关旧文档：`docs/plans/计划-Phase3联网半边.md` 里「CF API Key 只读环境变量、禁止硬编码」的约束
> **已被本计划替代**（依旧禁止硬编码，但来源扩展为「环境变量 → 本机注册表」，并新增首次引导流程）。

## 1. 目标

1. 用户第一次使用 CurseForge（CF）源搜索/下载资源且本机没有 Key 时，启动器自动引导其前往
   `console.curseforge.com` 申请，并把粘贴回来的 Key 写入**本机注册表**。
2. Key 写入后**当次即生效**，第二次启动直接读注册表，全程不再弹窗、不需要设置环境变量。
3. 保留环境变量 `PCL_CURSEFORGE_API_KEY` 作为更高优先级来源（CI / 高级用户覆盖）。
4. 不把 Key 写进日志、不写进任何源码或配置文件。

可验证标准：新机器上首次选中 CurseForge 源搜索 → 弹引导 → 粘贴 Key → `HKCU\Software\PCLDebug`
出现 `CurseForgeApiKey` → 当次搜索走 CF；重启后直接可用且不弹窗。

## 2. 前置条件与阻塞项

- **硬事实**：CurseForge 官方没有程序化签发 Key 的接口，`console.curseforge.com` 必须登录后人工创建，
  因此「自动申请」只能是「自动引导 + 自动持久化」，无法全自动签发。用户已确认选择「首次引导申请」。
- 无其它阻塞项。

## 3. 现状分析

- `ModSecret.CurseForgeAPIKey` 只在类型初始化时读环境变量，缺省空串；`SecretHeadersSign` 还无条件附加
  空的 `x-api-key` 头（已知低危缺陷）。
- `ResourceSourceGate.EnsureInitialized` 启动时把 Key 注入 `ResourceSigningOptions.Default`，
  `CurseForgeProvider.IsAvailable` 依赖该 options 实例；无 Key 时整源降级 Modrinth。
- `PageResource.ApplySourceAvailability` 无 Key 时把 CurseForge 选项置灰并回退「全部」，
  用户没有任何入口自行配置（只能去改环境变量并重启）。
- 注册表设置统一走 `HKCU\Software\PCLDebug`（`ModSecret.RegFolder`），`RegistryUtils` 已封装读写。

## 4. 改动文件清单

| 文件 | 改动 |
|---|---|
| `pcl-next/Modules/Resource/CurseForgeKeyStore.cs`（新增） | Key 解析（环境变量 → 注册表）、写入、清除、格式校验 |
| `pcl-next/Modules/ModSecret.cs` | `CurseForgeAPIKey` 改为惰性属性；空 Key 不再附加 `x-api-key` 头 |
| `pcl-next/Modules/Resource/ResourceSourceGate.cs` | 新增 `EnsureCurseForgeKey` / `ApplyCurseForgeKey` / `ClearCurseForgeKey`，Key 变更即时同步到 options |
| `pcl-next/Pages/PageDownload/Resource/PageResource.xaml.cs` | 首次含 CF 源的搜索前引导；CF 选项不再置灰；提示文案改为「首次引导」 |
| `pcl-next/Pages/PageSetup/PageSetupDownload.xaml(.cs)` | 「社区资源」卡片新增「CurseForge 密钥」行：配置/更换/清除 + 来源状态 |
| `pcl-next/Pages/PageDownload/PageDownloadInstall.xaml.cs` | OptiFabric 缺 Key 提示改为指向引导入口 |
| `PCL.Download/ResourceProviderRegistry.cs` | 降级文案改为「未配置 API Key，首次使用会引导」 |
| `PCL.Download/CurseForgeProvider.cs`、`ResourceSigning.cs` | 可用性/签名注释与不可用原因同步为「宿主注入（环境变量或注册表）」 |

明确不做：不写系统环境变量、不内置/硬编码任何 Key、不抓取第三方站点的前端 Key、不改请求签名核心逻辑。

## 5. 改动要点

1. **取值优先级**：`PCL_CURSEFORGE_API_KEY` → `HKCU\Software\PCLDebug\CurseForgeApiKey` → 空。
   `ModSecret.CurseForgeAPIKey` 首次访问时解析并缓存，赋值时只改内存缓存。
2. **首次引导**（仅 UI 线程）：确认弹窗（前往申请 / 暂不配置）→ 打开官方控制台 → 输入弹窗粘贴
   → 校验（8~128 字符、无空白，最多重试 3 次）→ 写注册表 → 就地更新 `ResourceSigningOptions.Default`，
   `CurseForgeProvider` 持有同一实例，`IsAvailable` 立即变 True，无需重启。
3. **触发点**：`PageResource.StartNewSearch` 在构建请求前判断所选来源是否包含 CF，包含则调用引导；
   引导后刷新页面提示条。设置页可随时「更换/清除」。
4. **安全**：日志只输出「已写入/已生效/已清除」，不输出 Key；Key 不进源码、不进配置文件。

## 6. 回归影响面

- 有环境变量的用户行为不变（仍优先，且不再发送空 Key 头）。
- 无 Key 用户：原先 CF 选项置灰 → 现在可选中并触发一次引导；取消后仍按 Modrinth 降级，不阻断搜索。
- `ResourceProviderRegistry.CurseForgeDisabledNotice` 文案变化：测试全部按常量断言，不断言字面量。
- 设置页新增控件不影响既有 SettingService 绑定。

## 7. 验证步骤

1. `.\scripts\Build.ps1 -Channel Dev -Rid win-x64` 零错误。
2. 删除注册表值（`Remove-ItemProperty HKCU:\Software\PCLDebug -Name CurseForgeApiKey -ErrorAction SilentlyContinue`），
   启动启动器 → 资源页选「CurseForge」→ 搜索 → 出现引导 → 取消：仍只走 Modrinth，页面有提示。
3. 再次搜索 → 前往申请 → 粘贴 Key → 当次搜索返回 CF 结果；`reg query HKCU\Software\PCLDebug /v CurseForgeApiKey` 有值。
4. 关闭后重启 → 不再弹窗，`PCL/Log1.txt` 无「未配置」降级日志，CF 源直接可用。
5. 设置 → 下载 → 社区资源 → 密钥行显示「已配置（来自本机注册表）」，点「清除」后恢复未配置。
6. 内核单测：`dotnet test PCL.Download.Tests/PCL.Download.Tests.csproj -c Release -r win-x64` 全绿。

## 8. 回滚方案

- 删除 `CurseForgeKeyStore.cs`，把 `ModSecret.CurseForgeAPIKey` 还原为环境变量静态字段，
  回退 `ResourceSourceGate` / `PageResource` / `PageSetupDownload` 的增量方法与控件，恢复原文案。
- 注册表值可保留（不参与旧逻辑），需要彻底恢复时删除 `CurseForgeApiKey` 值即可。
