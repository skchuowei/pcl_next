# 计划-联机 IPv6 本地入口

> 状态：Phase 1 落地（2026-12-05）
> 关联：`docs/plans/计划-联机大厅移植.md`（EasyTier 承载层）、`docs/经验与踩坑.md`（联机章节）
> 定位：给联机大厅加一条「不花钱的公网入口」，先做本机能力，不碰光猫与 DDNS。

## 一、目标

让启动器自己回答一个问题：**这台机器能不能把 MC 服务器直接发布到公网 IPv6 上，地址是什么。**

Phase 1 的可验证标准：

1. 枚举本机全部 IPv6 单播地址，并正确分类为全局 / ULA / 链路本地 / 过渡技术；
2. 能把 Windows 隐私扩展生成的**临时地址**从候选里剔除（临时地址几小时一换，发布出去必然当天失效）；
3. 能把虚拟网卡（Hyper-V / TAP / ZeroTier / EasyTier / Tailscale 等）排除在发布候选之外；
4. 给出 `[地址]:端口` 形式的分享串，且自动去掉 `%zone` 后缀、补齐方括号；
5. 双栈监听与地址自连两项本地验证可独立跑通；
6. 以上全部在进程内完成，**不发起任何网络请求**，开服前可无条件调用。

**明确不做（留给后续阶段）**：外网回连探测、DDNS、光猫放行引导、自动降级到中转。这四项都需要外部条件，单独立项。

## 二、前置与阻塞

| 项 | 现状 | 处置 |
|---|---|---|
| 联通与承载层 | 现网走 EasyTier overlay，`ModLinkSession` 为 EasyTier 专用状态机 | Phase 1 不改 `ModLinkSession`，新模块独立可调用 |
| 工作区状态 | `PCL_NEXT_Windows` 存在大量前序未提交改动 | 本轮只新增文件 + 改动 `Application.xaml.cs` 一处，不触碰其他脏文件 |
| 网络依赖 | 无 | 唯一可选的联网探针在自检里，失败不判失败 |

## 三、现状分析

- `ModLinkProbe` 只做「局域网端口探测」（从日志与进程监听里找 MC 端口），与公网入口无关。
- 设置页的「启用 IPv6」映射的是 EasyTier 的 `--disable-ipv6`，只管 overlay 内部走不走 v6，**与「本机是否有公网 IPv6」无关**，直接复用会误导用户。
- 因此需要一个独立模块，只负责「本机 IPv6 入口能力」，不掺进 overlay 参数拼装。

## 四、改动文件清单

| 文件 | 改动 | 边界 |
|---|---|---|
| `pcl-next/Modules/Link/ModLinkIpv6.cs` | **新增**：地址枚举与分类、最佳地址选择、分享串生成、双栈绑定、地址自连、人读摘要 | 不联网、不改任何持久化设置 |
| `pcl-next/Modules/Link/ModLinkIpv6SelfTest.cs` | **新增**：`--link-ipv6-test` 自检，报告写 `PCL\link-ipv6-test.txt` | 只读系统状态，不写注册表 |
| `pcl-next/Application.xaml.cs` | 自检入口表与 `--link-ipv6-test` 分派 | 仅新增一个分支，不动其他自检 |

**明确不做**：不改 `ModLinkSession` / `PageLinkMain` / `Settings`（三者均处于未提交改动状态，改动会污染他人工作）；不新增设置项；不引入任何第三方包。

## 五、改动要点

### 5.1 分类判定

- 全局单播：首字节满足 `2000::/3`；
- 唯一本地：`fc00::/7`（不走已废弃的 `IsIPv6SiteLocal`，它只覆盖 `fec0::/10`）；
- 链路本地：`fe80::/10`；
- 过渡技术：Teredo `2001::/32`、6to4 `2002::/16`、IPv4 映射地址；
- 临时地址：`UnicastIPAddressInformation.IsTransient`（.NET 6+ 暴露 `IP_ADAPTER_ADDRESS_TRANSIENT`），取不到时按非临时处理，不抛错。

### 5.2 最佳地址评分

只用于排序，不参与可用性判定。全局 +50、非临时 +30、非虚拟网卡 +15、有网关 +10、SLAAC +5、`/64` +3、网卡 Up +5、过渡技术 −100。

`Pick()` 的硬条件：全局 + 非临时 + 非过渡 + 网卡 Up + 非虚拟网卡，任一不满足即不选。

### 5.3 就绪度

`NoStack / OnlyLinkLocal / OnlyUniqueLocal / OnlyTemporary / Ready` 五档，每档配一句可直接显示给用户的下一步建议（`Advice()`）。

### 5.4 验证手段

- `TryDualStackBind`：`[::]` + `DualMode=true` 绑一次，返回实际端口；
- `TrySelfConnect`：在指定地址上起临时监听，再从本机连回去收发 1 字节。通过只证明「地址确实绑在本机、协议栈可用」，**不代表外网可达**，报告里明确写出这一点。

## 六、回归影响面

| 可能受影响 | 说明 | 兜底 |
|---|---|---|
| 启动流程 | `Application.xaml.cs` 只多一个自检分支，且仅在带 `--link-ipv6-test` 时触发 | 分支在 `Environment.Exit` 前返回，正常启动路径不变 |
| 端口占用 | 自检绑定都用 0 端口，由系统分配 | 用完立即 `Dispose` |
| 联机现有链路 | 新模块无调用方，纯新增 | 删除文件即回滚 |

## 七、验证步骤

1. `dotnet build pcl-next\pcl-next.csproj -c Release -r win-x64 --self-contained -p:PclChannel=Dev`，0 错误；
2. 运行 `pcl-next.exe --link-ipv6-test`，检查 `PCL\link-ipv6-test.txt`：
   - `[0]` 地址条数与本机 `ipconfig /all` 的 IPv6 行一致；
   - `[2]` 最佳地址不是虚拟网卡、不是临时地址；
   - `[3]` 双栈绑定成功；
   - `[4]` 自连成功；
   - `[5]` 分享串已去 zone、已加方括号；
3. 在**关闭 IPv6 的网卡**上复跑，`[1]` 应落到 `NoStack` 或 `OnlyLinkLocal`，且不崩溃。

## 八、回滚方案

删除 `ModLinkIpv6.cs`、`ModLinkIpv6SelfTest.cs`，并还原 `Application.xaml.cs` 的两处新增即可。无持久化数据、无版本兼容问题。

## 九、后续阶段（未开工）

| 阶段 | 内容 | 前置 |
|---|---|---|
| Phase 2 | 外网回连探测：本机上报 `地址+端口`，由探测接口从公网主动连一次并回报结果 | 需要一个几十行的探测接口 |
| Phase 3 | DDNS：监听网络变更与前缀刷新，自动更新 AAAA | 需要用户提供域名与 API Token |
| Phase 4 | 光猫/路由器放行引导 + 失败自动降级到中转 | 依赖中转通道先落地 |

## 十、实测记录（2026-12-05，开发机）

构建 `2.101.0.1-3.87`，`pcl-next.exe --link-ipv6-test` 报告摘录：

```
[0] 枚举到 IPv6 单播地址 9 个（WLAN：1 个 ULA /64、1 个 ULA /128 临时、1 个链路本地；
    其余 6 个为 Wi-Fi Direct / VMware / vEthernet 的链路本地）
[1] 就绪度：OnlyUniqueLocal
[3] 双栈绑定：True
[4] 地址自连：True
[6] 出站 IPv6：成功，出口 2408:8266:...（EUI-64 后缀）
[7] 拓扑判定：NAT66
```

**关键结论（值得记住）**：这台机器能正常访问纯 IPv6 网站，但网卡上**没有任何公网地址**，只有路由器下发的 `fd8c:` ULA。
说明光猫/路由器在做 NAT66（地址转换），而不是前缀委派。

- 判定方法可靠：`Get-NetIPAddress -AddressFamily IPv6` 的输出与模块枚举结果逐条一致（9 条），说明枚举没有漏项；
- 这类家庭网**永远无法做 IPv6 入站**，发出去的地址必然连不进来，只能走中转；
- 因此「出站通」不能作为「IPv6 可用」的依据，必须同时看「本机是否持有公网地址」，模块的 `Readiness` 与 `Topology()` 正是按这个双条件判的。

**另一个实测细节**：出站探针首次用 4 秒单端点，第二次直接超时导致误判为「无 IPv6 出站」。
改为双端点（`api6.ipify.org` + `ipv6.ip.sb`）+ 6 秒后稳定通过，并把超时单独判为「无法判断」而不是「不通」。
自检类工具只要联网，就必须区分「失败」与「超时」，否则报告会自相矛盾。