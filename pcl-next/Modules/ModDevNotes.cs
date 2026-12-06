using Microsoft.VisualBasic;

namespace PCL
{
    /// <summary>
/// 开发阶段提示与开发日志（内置，每版本硬编码）。
/// 
/// 与《分支与发布规范》§5.4 的 GitHub ReleaseNotes 互补，二者来源一致、侧重不同：
/// - GitHub ReleaseNotes：面向用户，讲清「改了什么、为什么改」，按 §5.4 的六章结构撰写；
/// - 本模块开发日志：面向开发者与内测用户，更侧重底层实现细节（架构迁移、并发模型、
///   缓存策略、协议/序列化、兼容性兜底等），是 ReleaseNotes 的「技术内参」。
/// 
/// 触发规则（由 FormMain 在「更新后第一次启动」统一触发，见 RunCountSub / UpgradeSub）：
/// 1. 仅在「开发阶段渠道」弹出：dev / slush / alpha / beta（即 Not ChannelIsOfficial）。
///    RC / 正式版 / SP（ChannelIsOfficial）不显示——发行版走 GitHub ReleaseNotes。
/// 2. 触发时机：仅「更新后第一次启动」一次。UpgradeSub 检测到版本升高时只写
///    SystemPendingUpdateLogFrom 标记，RunCountSub 读到后呈现更新日志 / 开发日志并清除标记；
///    全新安装首次启动（SystemCount = 1）与日常启动均不再弹出。
/// 3. 开发日志需经用户「确认查看」后展示（MyMsgBox 的 确定 即视为同意）。
/// 
/// 编写规则（开发人员完成开发后自行写入，每版本一条）：
/// - DevStageNotice：说明本版本的功能限制（哪些特性不可用 / 已知缺陷 / 使用注意）。
///   返回空字符串时调用方跳过该弹窗。
/// - DevChangelog：本版本的底层实现变更，按「重写 / 优化 / 修复」分类，
///   突出对用户不可见但影响行为 / 性能 / 稳定的技术细节。
///   返回空字符串时调用方跳过该弹窗。
/// - 必须按 VersionCode 分支（与 ModBase.VersionCode 对应）。新增版本时在 Select Case 里追加，
///   不要删除旧条目（历史版本升级时仍需读取对应版本的内容）。
/// - 本日志比 GitHub ReleaseNotes 更偏底层；用户侧可见的变更请同时写进 ReleaseNotes。
/// </summary>
    public static class ModDevNotes
    {

        /// <summary>
    /// 开发阶段提示：说明本版本的功能限制。仅在开发阶段渠道、「更新后第一次启动」时弹出。
    /// 为空字符串时调用方跳过弹窗。
    /// </summary>
        public static string DevStageNotice
        {
            get
            {
                // 原 VB 为 Select Case ModBase.VersionCode；VersionCode 是编译期常量（当前 5005），
                // C# 会把其余分支判为不可达（CS0162）。这些分支是历史版本的记录、按规则不能删除，
                // 故经局部变量取值以避免常量折叠误判，行为不变。
                int versionCode = ModBase.VersionCode;
                switch (versionCode)
                {
                    case 5100: // dev 2.101.0.1
                        {
                            return "你正在使用 PCL Next 的开发版（dev）。本版是 dev 渠道解禁后的首个对外快照，账号、整合包、Mod 汉化、联机 IPv6、扩展框架与 CLI 多条线并行落地，功能与行为都可能在后续版本回退或重构。" + Constants.vbCrLf + Constants.vbCrLf + "本版本已知限制：" + Constants.vbCrLf + "- 下载 UI 编排外壳与部分安装复合体内部子列表仍是旧实现；" + Constants.vbCrLf + "- 扩展框架、启动编排指纹缓存、内容库硬链接去重为实验性开关，dev 默认开启，行为后续可能调整；" + Constants.vbCrLf + "- 联机 IPv6 / DDNS / 可达性验证依赖家庭网络与公网环境，部分 NAT 类型下无法直连；" + Constants.vbCrLf + "- 远程主页第三方预设源存在供应链风险（类型黑名单兜底）；#9440 启动取消残留尚未修复；" + Constants.vbCrLf + "- C# 完整重写尚未完成，配置与存档结构可能在后续版本调整，建议定期备份；遇到异常请附 PCL/Log1.txt。";
                        }
                    case 5005: // dev 2.100.0.6
                        {
                            return "你正在使用 PCL Next 的开发版（dev）。本版完成下载功能的修复与真机回归：" + "NeoForge / Forge 安装器参数、安装器所需 Java 版本、Modrinth 版本列表、资源搜索与版本图标加载均已修复；" + "安装编排的步骤、权重、Block 与下载清单改由 C# 描述符决定，VB 只做无逻辑装配。" + Constants.vbCrLf + Constants.vbCrLf + "本版本已知限制：" + Constants.vbCrLf + "- 下载 UI 的编排外壳（加载器树生成、任务列表与进度）仍是 VB；五个安装复合体的内部子列表尚未下沉（P4-B 批次 2）；" + Constants.vbCrLf + "- 六类加载器列表仍未逐类真机安装冒烟；" + Constants.vbCrLf + "- 未配置 PCL_CURSEFORGE_API_KEY 时 OptiFabric 会跳过 CurseForge 直查、返回空列表；" + Constants.vbCrLf + "- C# 完整重写尚未完成，Phase 6（下线 VB 下载模块）未开始；" + Constants.vbCrLf + "- 配置与存档结构可能在后续版本调整，建议定期备份；遇到异常请附 PCL/Log1.txt。";
                        }
                    case 5004: // dev 2.100.0.5
                        {
                            return "你正在使用 PCL Next 的开发版（dev）。本版把安装流程里的纯逻辑搬进了 C# —— " + "版本合并、Forge/NeoForge/OptiFine 安装器的参数推导、OptiFine 与 LiteLoader 的版本 json、" + "安装临时目录布局、修改安装的变更计划；实例 Mod 页的本地列表与在线反查也改由 C# 提供。" + "另外修复了内核日志从不写进日志文件的问题，现在 PCL/Log1.txt 里能看到下载与安装的内核日志。" + Constants.vbCrLf + Constants.vbCrLf + "本版本已知限制：" + Constants.vbCrLf + "- 下载 UI 的编排外壳（加载器树的生成、任务列表与进度）仍是旧实现，纯逻辑虽已换到 C#；" + Constants.vbCrLf + "- 六类加载器列表仍未逐类真机安装冒烟，遇到条目异常请附 PCL/Log1.txt；" + Constants.vbCrLf + "- 修改安装里「清单有没有这一项」与「待删除列表去重」用了不同的比较规则（前者区分大小写、" + "后者忽略），本版只补用例锁住现状、未统一；" + Constants.vbCrLf + "- 配置与存档结构可能在后续版本调整，建议定期备份；遇到异常请附 PCL/Log1.txt。";
                        }
                    case 5003: // dev 2.100.0.4
                        {
                            return "你正在使用 PCL Next 的开发版（dev）。本版补齐了资源子系统的联网半边（平台接口、密钥降级、" + "在线反查），并把下载页的数据源全部切到了 C#：MC 版本清单、资源详情页、六类加载器列表" + "（OptiFine / Forge / NeoForge / LiteLoader / Fabric）；dev.2 起欠下的四项真机验证已清偿。" + Constants.vbCrLf + Constants.vbCrLf + "本版本已知限制：" + Constants.vbCrLf + "- 未配置环境变量 PCL_CURSEFORGE_API_KEY 时只有 Modrinth 源，资源页会给出提示；" + Constants.vbCrLf + "- 下载 UI 的编排层（安装流程、任务列表与进度）仍是旧实现，数据源虽已换到 C#；" + Constants.vbCrLf + "- Mod 管理页的本地更新检测仍走旧实现；" + Constants.vbCrLf + "- 六类加载器列表本版只做了单测（20 例）与反向验证，未逐类真机安装冒烟，遇到条目异常请附 PCL/Log1.txt；" + Constants.vbCrLf + "- 配置与存档结构可能在后续版本调整，建议定期备份；遇到异常请附 PCL/Log1.txt。";
                        }
                    case 5002: // dev 2.100.0.3
                        {
                            return "你正在使用 PCL 的开发版（dev）。本项目仍在用 C# 重写 PCL，本版把资源子系统的" + "搜索、版本解析、本地扫描三块平移到了 C#，但尚未接入界面，实际使用仍是旧实现。" + Constants.vbCrLf + Constants.vbCrLf + "本版本已知限制：" + Constants.vbCrLf + "- C# 资源模块已就位但未接管，搜索 / 本地 Mod 识别行为与上一版一致；" + Constants.vbCrLf + "- 资源子系统的联网半边（平台接口、密钥、在线反查）仍是旧实现，尚未迁移；" + Constants.vbCrLf + "- 本版未做真机验证：下载、安装、启动链路未实际跑通，遇到异常请附 PCL/Log1.txt；" + Constants.vbCrLf + "- 配置与存档结构可能在后续版本调整，建议定期备份。";
                        }
                    case 5000: // dev 2.100.0.1
                        {
                            return "你正在使用 PCL 的开发版（dev）。本项目仍处于用 C# 重写 PCL 的过程中，" + "主程序以 VB 为主、下载服务 C# 化尚在推进，功能可能随时变动、存在已知缺陷。" + Constants.vbCrLf + Constants.vbCrLf + "本版本已知限制：" + Constants.vbCrLf + "- 部分模块仍沿用旧 PCL2 实现，行为可能与最终版不一致；" + Constants.vbCrLf + "- 下载 / 整合包等链路仍在迁移，遇到异常请反馈；" + Constants.vbCrLf + "- 配置与存档结构可能在后续版本调整，建议定期备份。";
                        }

                    default:
                        {
                            return "";
                        }
                }
            }
        }

        /// <summary>
    /// 开发日志：本版本的底层实现变更，侧重实现细节。仅在开发阶段渠道、首次启动 / 版本升级时展示。
    /// 为空字符串时调用方跳过弹窗。
    /// </summary>
        public static string DevChangelog
        {
            get
            {
                // 原 VB 为 Select Case ModBase.VersionCode；VersionCode 是编译期常量（当前 5005），
                // C# 会把其余分支判为不可达（CS0162）。这些分支是历史版本的记录、按规则不能删除，
                // 故经局部变量取值以避免常量折叠误判，行为不变。
                int versionCode = ModBase.VersionCode;
                switch (versionCode)
                {
                    case 5100: // dev 2.101.0.1
                        {
                            return "· 架构：新建 PCL.Core 内核工程，GUI 与 CLI 共用下载策略实现；CLI 新增跨平台联机内核与 pclcli link 命令，六个子命令 download/install/loader/resource/link/selftest。" + Constants.vbCrLf + "· 架构：扩展框架分 E1 声明式扩展与 L1 代码级扩展，配扩展市场页与设置页；--safe-ext 本次启动跳过全部代码扩展。" + Constants.vbCrLf + "· 架构：联机大厅协议 + 房主准入网关，网关隧道由短进程改为常驻子进程（进程退出不再断线）；Next 协议 v1.1，互通兼容 PCL2-CE / 陶瓦大厅邀请码与 Scaffolding。" + Constants.vbCrLf + "· 优化：IPv6 链路——本机入口能力探测、DDNS（Cloudflare/DNSPod/阿里云，幂等 + 指数退避）、外网可达性（STUN 判 NAT66 + 回连探测）、开服入口一键自检（端口监听 + 防火墙 + 五层归因）。" + Constants.vbCrLf + "· 优化：启动编排支持 classpath 指纹缓存与 argfile（实验）；实例内容库硬链接去重 + 引用记录（实验）；游戏文件夹结构三档切换。" + Constants.vbCrLf + "· 优化：下载多源并行 + 区间校验补洞；区间账本 + 合并按偏移写，杜绝重复字节撑大文件；主机并发按主机分档，官方 CDN 16 连接；任务页阶段耗时 / 最慢文件 / 并发数。" + Constants.vbCrLf + "· 优化：账号区按三态模型重做（完成态 / 选择态 / 新建档案），双层皮肤头像；账号名称与密码成对提升 / 删除，支持同一登录方式保存多个账号。" + Constants.vbCrLf + "· 修复：反馈 / 错误报告链接由上游仓库改指本仓库；移除启动期 net48 注册表检查与 OldEnvironmentAssert 旧异常兜底（.NET 10 自包含不依赖系统 net48）。" + Constants.vbCrLf + "· 修复：下载任务收尾误清空全局文件表导致加载器卡死；分块合并按偏移写回，防重复字节累积撑大文件。" + Constants.vbCrLf + "· 修复：账号区登录结果取值 InvalidCastException、第三方账号 LoginType 被正版 / 离线单选覆盖、Frm 未创建时回退设置账号、删除账号前补确认弹窗。" + Constants.vbCrLf + "· 修复：联机网关握手超时在 Linux 传 0 非法；建房复用同一端口触发 EasyTier 10048；成员列表补网络层加入者；安全模式补 aes-gcm；下载源 ghfast 优先 + 慢源熔断。" + Constants.vbCrLf + "· 修复：整合包在线更新版本文件名、子任务输出绑定、未启动临时目录清理、汉化对照表入口。" + Constants.vbCrLf + "· 构建：构建号改「提交数 + 本机累计编译次数」，每次编译 +0.01；构建标识加内容指纹与 UUID，禁止手工版本段后缀；CI 密钥注入收口到 ModSecret.cs 唯一编译入口。" + Constants.vbCrLf + "· 测试：Download 615 例、Core 16 例全绿；CLI offline 自检 6 项通过；win-x64 / win-arm64 Release self-contained 0 错误。";
                        }
                    case 5005: // dev 2.100.0.6
                        {
                            return "· 重写：口径 A 落地——InstallTaskDescriptor / InstallTaskPlanner.Describe 输出全部编排决策与任务描述符，" + "InstallPlanStep 挂 Task/Inputs/Outputs/SubSteps/DownloadKinds/Cancel/ReportsProgress/SubStepsSource；" + "NetFileDescriptorKind 扩到 13 类，收编 VB FileChecker 的逐类校验口径。" + Constants.vbCrLf + "· 重写：LoaderPlanAdapter.vb 薄装配层——McInstallLoadersGet 196 行降至 91 行，" + "7 处 If 组件已选 与 14 处 Plan.GetStep 归零，名称/权重/Block/Show 一律读 DTO，执行 lambda 不变。" + Constants.vbCrLf + @"· 修复：InstallerArguments.QuoteDirectory 统一去路径尾斜杠——RequestTaskTempFolder 返回尾 \，" + @"包进命令行引号后，尾斜杠吞掉了转义，gameDir 参数末尾多出一个字面引号，安装器拿到不存在的目录；盘符根 C:\ 在引号内写 \\。" + Constants.vbCrLf + "· 修复：JavaRequirement.ReadRequiredJavaMajor 读原版 json 的 javaVersion.majorVersion（兼容旧 java_version），" + "≥22 时先精确匹配该主版本，本机没有才放宽为 AtLeast；旧口径按 JavaList 顺序取首个通过者，26.3 需 25 却选到 21。" + Constants.vbCrLf + "· 修复：Settings.vb 补注册 SystemPendingUpdateLogFrom——未注册导致每次启动抛 KeyNotFoundException，" + "连带跳过 ServerLoader.Start() 与临时目录清理。" + Constants.vbCrLf + "· 修复：ResourceVersion.FromPlatformJson 的 Modrinth Id 改取 data[\"id\"]（回退 project_id）——" + "旧口径让 DistinctBy(a => a.Id) 把同一项目的 1221 个版本压成 1 条。" + Constants.vbCrLf + "· 降级：无 PCL_CURSEFORGE_API_KEY 时 DlOptiFabricLoader 跳过 CF 项目 322385 直查、返回空列表并记日志（Modrinth 无 optifabric 项目）。" + Constants.vbCrLf + "· 修复：MyBitmap 归一化旧程序集名 pack URI（Plain Craft Launcher 2;component/Images/...）。" + Constants.vbCrLf + "· 测试：568 例全绿；InstallerArguments 26 例、描述符 60 例、多版本不折叠守门用例各含变异反证。";
                        }
                    case 5004: // dev 2.100.0.5
                        {
                            return "· 重写：安装编排的纯逻辑入 PCL.Download——VersionMerger（版本 json 合并）、" + "ForgelikeInstaller（Forge/NeoForge 安装器参数与进度）、OptiFineInstaller（参数与 Java 版本探测）、" + "OptiFineProfile（镜像地址与旧式版本 json）、LiteLoaderProfile、FabricProfile、" + "ForgeRecommended（推荐版本缓存）、InstallLayout（安装目录布局与清单字符串规则）、" + "InstallCommitPlanner（修改安装的变更计划）。" + Constants.vbCrLf + "· 重写：JObject.Merge 的语义在 System.Text.Json 上逐条复现——数组拼接（目标在前）、" + "来源 null 忽略、对象递归、其余替换；minecraftArguments 的取值吸附到 flag 的规则一并保留。" + Constants.vbCrLf + "· 重写：实例 Mod 页接管——LocalResourceLoaders.vb 345 行降至 139 行；新增 PrimeHashes，" + "宿主把已算好的 SHA1/Murmur 灌进内核，避免每次打开页面重读整个 mods 目录。" + Constants.vbCrLf + "· 优化：宿主挂接 DownloadLog.InfoSink/WarnSink——此前 GUI 从未挂接，Phase 3/4 迁进内核的日志" + "全写进 Console，Log1.txt 里一行都没有。" + Constants.vbCrLf + "· 优化：OptiFine 候选源推导由「安装」与「另存为」两处收敛为一处（两处已开始漂移）。" + Constants.vbCrLf + "· 优化：CI 拆线——Windows 构建与 Linux 内核门禁各自 workflow、各自出结论；Windows 侧补跑全部单测，" + "此前 452 例只在 Linux 跑，「Windows 全绿」实际只等于「能编译」。" + Constants.vbCrLf + "· 修复：快照版本的 Forge 安装器「另存为」必定 404——拼 maven 路径时漏了把 - 换成 _。" + Constants.vbCrLf + "· 修复：OptiFine 所需 Java 版本的四种探测失败原因全部退化成同一句日志，现已分别带出。";
                        }
                    case 5003: // dev 2.100.0.4
                        {
                            return "· 重写：资源子系统联网半边入 PCL.Download——IResourceProvider（工程查询/批量/版本枚举/指纹反查/搜索分页）、" + "CurseForge/Modrinth 适配器、候选源解析（官方+MCIM 多镜像，逐候选超时）、请求签名（UA/Referer/x-api-key/{CDN}）。" + Constants.vbCrLf + "· 重写：LocalResourceOnlineLoader——指纹反查（CF Murmur2 去空白 / Modrinth SHA1）→ 工程回填 → 更新检测 → " + "下载源合并，缓存键为「指纹 + 原版版本 + 加载器」、时效 6 小时。" + Constants.vbCrLf + "· 重写：下载页搜索与列表的数据源由 VB 改由 ResourceProviderRegistry.Search 提供（Phase 4 首步）；" + "融合/IsLike 去重/评分排序仍单点在 C# ResourceSearcher 内，registry 只做源收敛。" + Constants.vbCrLf + "· 修复：宿主从未注入 ResourceApi.Default，C# 联网方法一律抛「未注入 IResourceApi」；现于启动时注入 " + "ResourceSigningOptions.Default 与 HttpResourceApi（失败仅告警）。" + Constants.vbCrLf + "· 修复：DelegatingHandler 的同步 Send 路径不经 SendAsync，只重写后者会丢失 UA 与 x-api-key；" + "已同时重写同步 Send（由单测抓出）。" + Constants.vbCrLf + "· 修复：CF exactMatches 的 file 对象缺 gameId 会被 FromPlatformJson 误判为 Modrinth 并丢加载器标记，Provider 侧补注入。" + Constants.vbCrLf + "· 修复：dev.3 标签构建漏含引擎修复（工作区未提交），线上仍会 NeoForge 卡 2%/16%、速度掉零不补分块、进度 NaN%；" + "已纳入本版：分块退避、429/503 主机冷却、读停滞超时、首包对冲、死源快判、慢源换源续传、MaxChunksPerHost、进度原子镜像。" + Constants.vbCrLf + "· 限流：429/5xx 冷却 5000ms 后换下一个候选（尊重 Retry-After，上限同值）；4xx 立即失败不换源。" + Constants.vbCrLf + "· 降级：PCL_CURSEFORGE_API_KEY 缺失时 CurseForge 源置灰并给出可展示文案，请求自动改由 Modrinth 承接，不抛错中断。" + Constants.vbCrLf + "· 重写：下载数据源三块入 PCL.Download——MC 版本清单（McVersionManifestClient，三档源排期 + 特供合并 + Drop 分组）、" + "资源详情页（ResourceVersion.FromProjectId，工程查询 → 版本枚举 → 依赖补全）、六类加载器列表" + "（LoaderListClient，OptiFine/Forge MC 版本/Forge 版本/NeoForge/LiteLoader/Fabric）。VB 侧只留 LoaderTask 外壳与结果投影。" + Constants.vbCrLf + "· 重构：候选源竞速抽成 SourceRace，版本清单与六类加载器列表共用；保留「已启动源全部失败 → 立即启动下一个」加速、" + "单源 45s 兜底、取消返回 null。此前加载器列表要先等到下一个源的排期时刻（最坏 60s）才换源。" + Constants.vbCrLf + "· 新增：IDirectTextResourceApi 文本通道——OptiFine 官方页与 Forge 版本列表页是 HTML，走 JSON 通道会在解析阶段" + "抛 Parse 并被当成源故障；HttpResourceApi 的单次请求拆成 SendOnceText（传输 + 错误归类）与 JSON 解析两层。" + Constants.vbCrLf + "· 缓存：LoaderListClient 实例内按 Kind|参数|后缀 缓存，forceRestart 绕过，对齐旧实现「子加载器结果复用」的进程内语义。" + Constants.vbCrLf + "· 透传：LiteLoader 原样保存 endpoint token（安装编排要读 tweakClass / libraries / version，强类型化会丢字段）、" + "Fabric 整份 JSON 交给 UI（直接读 game / loader / installer 三个数组）。" + Constants.vbCrLf + "· 保留：Forge 的「司马版本」分支补全与 1.7.10 分支注入、LiteLoader 的 1.8/1.9 文件名补 .0、NeoForge 过滤不可下载的 47.1.82。" + "这些决定已装实例能否被反查到，未做「顺手改对」。" + Constants.vbCrLf + "· 删除：DlSourceLoader / DlSourceLoaderCancel（六类入口迁完后全仓无引用）、ModDownloadLib.McDownloadForgeRecommendedGet" + "（推荐版本改由 C# 读同一份 Cache/ForgeRecommendedList.json）。VB 净减 435 行。" + Constants.vbCrLf + "· 测试：LoaderListTests 20 例；反向验证 5 条变异（去掉加速 / 改坏 installer 优先级 / 不过滤 47.1.82 / 去掉 .0 补全 / 忽略 forceRestart）" + "均被抓，其中「installer 优先于 universal」原本没有用例守着，已补夹具与用例。";
                        }
                    case 5002: // dev 2.100.0.3
                        {
                            return "· 重写：资源子系统前半平移为 C#（PCL.Download，net10.0）——" + "统一 HashType（MD5/SHA1/SHA256/SHA512/MurmurHash2）、ResourceProject/ResourceVersion 双平台解析、" + "ResourceSearcher 双站融合搜索与 IsLike 跨站去重、LocalResourceFile/Scanner 本地双哈希识别与归类。" + Constants.vbCrLf + "· 优化：资源侧运行时数据改由 ResourceConfig 静态钩子注入（MC 百科条目、繁简转换），" + "不再反向引用主工程，C# 侧可在非 Windows 环境编译与跑单测。" + Constants.vbCrLf + "· 修复：CF 指纹只移除 0x09/0x0A/0x0D/0x20 四类空白（误删 0x0B/0x0C 会导致指纹与 CF 官方不一致）。" + Constants.vbCrLf + "· 修复：MurmurHash2 尾块按上游逐项赋值语义实现，未照搬标准 fall-through 累加。" + Constants.vbCrLf + "· 修复：CF 文件对象判别严格按 gameId 存在性，判别错会走 Modrinth 分支并丢失加载器标记。" + Constants.vbCrLf + "· 保留：IsLike 中「游戏版本 Drops 完全相同即判为不同工程」的上游反判怪癖，未按常理化改写。";
                        }
                    case 5001: // dev 2.100.0.2
                        {
                            return "· 修复：渠道条件编译常量不一致——PclChannelConstant 与代码判断的" + " PCL_CHANNEL_* 不匹配，除 dev 外的所有渠道都会被编成 dev。" + "已对齐并新增 PclChannelGuard 强制重编校验（渠道变更时自动清理旧程序集）。" + Constants.vbCrLf + "· 修复：代号改名收尾（pc→rc），发布输出目录按渠道隔离到 bin-net10/<渠道>。" + Constants.vbCrLf + "· 本构建起包含 v2.100.0.1-dev.1 标签之后的全源连接挂起静默卡死修复（真机 NeoForge 复现）。";
                        }
                    case 5000: // dev 2.100.0.1
                        {
                            return "· 重写：主程序运行时由 .NET Framework 迁移到 .NET 10，启用新的应用模型与异步调用栈。" + Constants.vbCrLf + "· 优化：下载服务完成 C# 化并接入主程序，采用多源并发、分片续传、断点续传与一致性校验。" + Constants.vbCrLf + "· 修复：社区资源加载器在 .NET Core 下全部失败——需显式注册 GBK 等代码页（Encoding.RegisterProvider）。" + Constants.vbCrLf + "· 修复：命中 HTTP 缓存的响应整体失败——缓存响应头残留 Transfer-Encoding，需在落盘前剥离。" + Constants.vbCrLf + "· 修复：旧版 HTTP 缓存目录不可读，切换到 Cache/HttpV2 并做兼容回退。" + Constants.vbCrLf + "· 修复：帮助页加载报未知类型 MyCard——内联 XAML 的 assembly= 引用漏改 10 处。" + Constants.vbCrLf + "· 修复：单例检查与自动更新残留清理遗漏更名后的 pcl-next.exe。" + Constants.vbCrLf + "· 修复：全源连接挂起时的静默卡死——连接超时转义为明确 TimeoutException，新增 MinConnectTimeoutMilliseconds 并补换源留痕日志（真机 NeoForge 复现）。";
                        }

                    default:
                        {
                            return "";
                        }
                }
            }
        }

    }
}