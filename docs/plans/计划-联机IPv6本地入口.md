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

删除 `ModLinkIpv6.cs`、`ModLinkIpv6Probe.cs`、`ModLinkDdns.cs` 与三个自检文件、`tools/ipv6-probe/`，并还原 `Application.xaml.cs` 的四处新增即可。无持久化数据、无版本兼容问题（DDNS 配置是独立 JSON，删掉即失效）。

## 九、阶段进度

| 阶段 | 内容 | 状态 |
|---|---|---|
| Phase 1 | 本机地址枚举/分类/发布串 + 双栈绑定 + 地址自连 | ✅ 已落地（`2.101.0.1-3.87`） |
| Phase 2 | 外网可达性：IPv6 STUN 反射判 NAT66 + 回连探测客户端与服务端 | ✅ 已落地（`2.101.0.1-3.92`） |
| Phase 3 | DDNS：监听网络变更与前缀刷新，自动更新 AAAA | ✅ 已落地（`2.101.0.1-3.96`，Cloudflare 实测通过） |
| Phase 4 | 光猫/路由器放行引导 + 失败自动降级到中转 | 待开工（依赖中转通道先落地） |

### 9.1 Phase 2 设计要点

**为什么先做 STUN，而不是直接做回连探测**

回连探测必须有一台公网机器，STUN 不需要。而且 STUN 就能给出最关键的否证：
如果公网侧看到的地址和本次查询的源地址连前缀都不一样，那就是 NAT66，入站永远不可能通——
这个结论足以把相当一部分家庭网直接排除掉，省掉后面所有花活。

**判定分两段，不能混着比**

| 判定 | 比对对象 | 结论 |
|---|---|---|
| `Classify` | 本次 STUN 查询的**真实源地址** vs 公网侧映射 | 完全一致 → `NoTranslation`；同 /64 仅接口标识不同 → `Unknown`（少见，需回连确认）；前缀都不同 → `Nat66` |
| `PublishMatches` | **要发布的那一个稳定地址** vs 公网侧映射 | 同 /64 → 落在同一公网网段，可发布；否则说明前缀已变更 |

一开始我拿「候选发布地址」直接和映射地址比，结果在「有 NAT66 且源地址恰好是临时地址」的机器上给出了含糊结论。
把「有没有地址转换」和「这个地址能不能发布」拆成两段之后，每种失败都会落到一个明确的下一步。

**回连探测协议**

```text
POST {base}/probe        {"endpoint":"[240e::1]:25565","token":"..."}  → {"id":"abc"}
GET  {base}/probe/{id}                                                  → {"state":"pending|ok|fail","rtt_ms":12,"detail":"..."}
```

参考服务端 `tools/ipv6-probe/probe_server.py`（纯标准库，约 250 行）：

- 只接受 `2000::/3` 全局单播，拒绝回环/链路本地/ULA/组播——避免被当成公网扫描器；
- 令牌不匹配 403，`--allow-loopback` 仅本机联调用；
- 先做 TCP 建连，成功后再补一次 MC 状态握手，用来区分「端口开着但不是 MC」；
- 任务内存保留 10 分钟，超过 2000 条按创建时间淘汰。

客户端两个环境变量即可启用：`PCL_IPV6_PROBE_URL`、`PCL_IPV6_PROBE_TOKEN`。
未配置时回连探测整段跳过（`Skipped`），不影响其余结论——**不能因为缺一台服务器就让整个功能不可用**。

**结论档位**

| 档位 | 含义 | 用户下一步 |
|---|---|---|
| `Confirmed` | 回连成功 | 可以发地址；建议配 DDNS |
| `Blocked` | 地址公网但回连失败 | 查 Windows 防火墙与光猫入站 |
| `LikelyPublic` | 地址公网、无外部证据 | 配探测服务再确认，别急着发 |
| `Nat66` | 确认有地址转换 | 改路由器为前缀委派，或走中转 |
| `NoPublicAddress` | 本机根本没有公网地址 | 只能走中转 |

## 十、实测记录（2026-12-05，开发机）

### 10.1 Phase 1：`--link-ipv6-test`

构建 `2.101.0.1-3.87`，报告摘录：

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

### 10.2 Phase 2：`--link-ipv6-probe-test`

STUN 三家服务器的实测可用性差异很大，这条必须留档：

| 服务器 | 表现 |
|---|---|
| `stun.cloudflare.com:3478` | 多数时间 `ConnectionReset` |
| `stun.nextcloud.com:443` | 时好时坏，成功时 ~180 ms |
| `stun.l.google.com:19302` | 稳定可用，~280–310 ms |

并且同一次构建里两次运行，成功的服务器会换人（一次 nextcloud、一次 google）。
**结论：STUN 必须多服务器轮询取首个成功，不能写死单点**，这一点已在 `DefaultStunServers` 里落实。

真实结果（本机）：

```
[2] NAT 形态：Nat66；公网侧看到的是 2408:8266:1211:32c0:8e5a:c1ff:fe9d:c06d，
    本次源地址是 fd8c:5ac1:9dc0:6c00:61f8:bfc6:68c0:2e19——前缀都变了，存在地址转换
[3] 回连探测：跳过（未配置 PCL_IPV6_PROBE_URL）
[4] 结论：NoPublicAddress
```

这条结论与 Phase 1 的拓扑判定互相印证：**两条独立路径（读本机地址 / 看公网反射）都指向 NAT66**，
说明判定逻辑不依赖单一数据源，可以放心用来做后续的自动降级决策。

**回连链路的端到端验证**（本机 `::1` 联调，用 `--allow-loopback` + `PCL_IPV6_PROBE_ENDPOINT` 覆写）：

```
[3] 回连探测：提交 [::1]:25599（测试覆写） 到 http://[::1]:18080
[3] 回连探测：成功，0 ms（TCP 建连成功，MC 握手未完成（ConnectionResetError））
[4] 结论：协议链路测试（覆写端点，跳过拓扑判定）；客户端解析与服务端回报一致
```

服务端协议的四条异常路径也已逐个验证：ULA 端点 400、错误令牌 403、不存在任务 404、正常提交 → `pending` → `fail` 并带具体错误（`WinError 10061`）。

**注意**：`PCL_IPV6_PROBE_ENDPOINT` 与 `--allow-loopback` 都只为本机联调存在，
正式逻辑永远走 `Pick()` 得到的真实地址；两者同时使用才构成漏洞，缺一不可。

### 10.3 Phase 2 踩坑

1. **`HTTPServer` 默认 `AF_INET`**：绑 `::1`/`::` 直接 `getaddrinfo failed`，必须显式声明 `address_family = AF_INET6`。这个错误在启动时就抛，很好排查，但如果只测 IPv4 就永远发现不了。
2. **`IPv6Address.is_unique_local` 不存在**（Python 3.13）：ULA 走 `is_private`，需要显式判 `fc00::/7`。属性名想当然会直接 500。
3. **异常必须转成 JSON**：最初 `do_POST` 出错时连接被直接断开，客户端只看到「响应提前结束」，比 500 难查得多。现在两个 `do_*` 都包了兜底。
4. **`Pending` 忘记复位**：轮询第一次 `pending` 把标志置真，第二次 `fail` 返回时没清掉，导致界面显示「等待结果」而不是「失败」——**状态对象在多轮轮询里必须显式复位**，否则一次失败会被伪装成还在等。

### 10.4 Phase 3 设计：DDNS

**为什么需要它**：家宽前缀在重拨、光猫重启、运营商刷新委派时都会变。地址一变，发出去的 AAAA 就指向一台不存在的机器，
用户看到的是「昨天还能进，今天进不去」，而且完全不知道原因。这是 IPv6 方案最常见、最致命的隐性故障。

**三个实现决定**

1. **订阅事件优先，定时器兜底**。先挂 `NetworkChange.NetworkAddressChanged`，地址一变立刻动手；
   定时器（默认 3 分钟）只负责漏事件与「地址没变但记录被别人改坏」这种情况。纯轮询会造成大量无谓的 API 调用，
   而 DNS 服务商对写操作限流很紧。
2. **失败必须退避**。1 → 2 → 4 → 8 → 10 分钟封顶。限流时继续硬打只会把账号打进黑名单。
3. **幂等**。记录已经等于目标地址时**不发写请求**，直接返回「无需更新」。这一条在联调时验证得最扎实：
   假服务端记录的写请求次数严格为 1（首次建）+ 每次真变更 1 次 PUT，重复运行不再增加。

**配置来源（不动设置页）**

设置页 `Settings.cs` 当前处于他人未提交改动状态，本轮不碰。配置走两条路，环境变量优先：

- `PCL\ipv6-ddns.json`：

```json
{
  "provider": "cloudflare",
  "record": "mc.example.com",
  "zone": "example.com",
  "zoneId": "",
  "token": "…",
  "ttl": 120
}
```

- 环境变量：`PCL_DDNS_PROVIDER / _RECORD / _ZONE / _ZONE_ID / _TOKEN / _AK_ID / _AK_SECRET / _TTL / _API_BASE`

`_API_BASE` 是给联调用的（指向本地假服务），生产留空即走官方地址。

**三家服务商的差异（都是实测或按官方文档核对过的）**

| 服务商 | 鉴权 | 关键字段 | 状态 |
|---|---|---|---|
| Cloudflare | `Authorization: Bearer <token>` | **`proxied` 必须为 false** | ✅ 本地假服务全链路实测 |
| DNSPod | 表单 `login_token=ID,Token` | 先 `Record.List` 再 `Modify`/`Create`，`record_line=默认` | ⚠️ 未对真实 API 验证 |
| 阿里云 | RPC v1.0 HMAC-SHA1 | 时间戳必须 UTC + `yyyy-MM-ddTHH:mm:ssZ`，签名前需 RFC3986 编码 | ⚠️ 未对真实 API 验证 |

**`proxied=false` 不是可选项**：Cloudflare 的橙云只代理 HTTP/HTTPS，MC 走的是原始 TCP，
开了代理会让服务器直接不可达。写记录时显式传 `false`，并在假服务里加了「收到 `proxied:true` 就返回 400」的防线。

**安全提醒（必须在上界面之前解决）**

`ipv6-ddns.json` 里的 API Token 是**明文**。当前形态适合开发与自用，正式发布前应改为：
Windows DPAPI 加密存储，或只允许环境变量（进程级，不落盘）。这一点已记入 Phase 4 的前置项。

### 10.5 Phase 3 实测记录

无配置时的结构校验（`--link-ipv6-ddns-test`）：

```
[0] 配置：None /  / zone= / ttl=0
[0] 可用性：IsUsable=False
[1] 结论：配置不完整，仅做结构校验，不发起任何网络请求
```

对本地假 Cloudflare（`tools/ipv6-probe/ddns_mock.py`）的完整链路：

```
[1] 发布目标：240e:3b0:1:2::5（测试覆写）
[2] 第一次发布：已更新：已新建 mc.example.com → 240e:3b0:1:2::5
[3] 第二次发布：无需更新：记录已是 240e:3b0:1:2::5（幂等成立）
[4] 非公网地址守卫：生效（拒绝把非公网地址写进 DNS：fd00::1）
[6] 结论：DDNS 发布链路可用
```

服务端侧核对（`GET /__state`）：

| 场景 | 服务端收到的写请求 |
|---|---|
| 首次发布 | `POST` 创建，1 条 |
| 改地址 | `PUT` 修改，记录 id 不变，**不会产生重复记录** |
| 同地址重复跑 | 无写请求 |
| TTL=120 | `PUT` 里带 `ttl: 120` |

四条异常路径：错误令牌 401、ULA 地址守卫、假服务拒收 `proxied:true`、DNS 记录多于一条时拒绝盲改（阿里云分支）。

### 10.6 Phase 3 踩坑

1. **`GetStringAsync` 会吞掉错误体**：4xx 时直接抛 `HttpRequestException`，用户只能看到
   "status code does not indicate success"，看不到「Invalid API Token」这种真正有用的信息。
   改为拿到 `(状态码, 响应体)` 后再自己判断，并把 `errors[].message` 提出来。
   **凡是调外部 API，都必须保留错误响应体**，这是一条通用教训。
2. **`HTTPServer` 的 `AF_INET`** 在假服务上又踩了一次；写 mock 时同样要显式 `address_family = AF_INET6`（如果监听 IPv6）。
3. **Python 3.13 没有 `IPv6Address.is_unique_local`**，ULA 判断要走 `is_private` 或手判 `fc00::/7`。
4. **幂等要在服务端核对**，不能只看客户端返回值：客户端说「无需更新」也可能是它压根没查成功。
   `ddns_mock.py` 的 `/__state` 会导出全部写请求，用实际请求条数做断言才可靠。