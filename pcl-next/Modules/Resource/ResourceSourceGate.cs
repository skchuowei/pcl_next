using System;
using MeloongCore;
// 资源源可用性门面：把 C# 侧 ResourceProviderRegistry 的结论交给 VB 使用（dev.4 §2.1 A4 / C）。
// 职责有三：
// 1. 启动时注入 C# 侧的 ResourceApi.Default 与 ResourceSigningOptions.Default（C# 联网方法的前提）；
// 2. 没有 CurseForge API Key（环境变量与本机注册表均无）时收敛搜索源，避免向 CurseForge 发必然 403 的请求；
// 3. 给 UI 提供可直接展示的降级文案。
using DlPlatforms = PCL.Download.ResourcePlatforms;
using DlRegistry = PCL.Download.ResourceProviderRegistry;
using PCLCS;

namespace PCL
{

    public static class ResourceSourceGate
    {

        private readonly static object InitLock = new object();
        private static DlRegistry _Registry = null;
        private static Download.HttpResourceApi _HttpApi = null;
        // 用户本次运行里选过「暂不配置」后不再反复弹窗；重启或手动配置/清除后重新允许引导
        private static bool _KeyPromptDismissedThisRun;

        /// <summary>
    /// 初始化 C# 侧资源站客户端并注入全局默认请求器。可重复调用，只有首次生效。
    /// 未调用时，直接使用 C# 联网方法（Provider / 在线反查 / 融合搜索）会抛「未注入 IResourceApi」。
    /// </summary>
        public static void EnsureInitialized()
        {
            if (_Registry is not null)
                return;
            lock (InitLock)
            {
                if (_Registry is not null)
                    return;
                // 请求头规则与 ModSecret.SecretHeadersSign 保持一致：UA / Referer / x-api-key
                var Signing = new Download.ResourceSigningOptions()
                {
                    UserAgent = $"PCL2/{ModBase.VersionBaseName}.{(int)ModBase.BuildType}",
                    Referer = $"http://{ModBase.VersionCode}.open.pcl2.server/",
                    CurseForgeApiKey = ModSecret.CurseForgeAPIKey
                };
                Download.ResourceSigningOptions.Default = Signing;
                _HttpApi = new Download.HttpResourceApi(Signing);
                Download.ResourceApi.Default = _HttpApi;
                _Registry = DlRegistry.CreateDefault(_HttpApi, Signing);
                if (!Signing.HasCurseForgeApiKey)
                {
                    Logger.Info("未检测到 CurseForge API Key（环境变量与本机注册表均未配置），CurseForge 源将自动降级为 Modrinth");
                }
            }
        }

        /// <summary>
    /// 已初始化的 Provider 注册表。首次访问会自动完成 <see cref="EnsureInitialized"/>。
    /// </summary>
        public static DlRegistry Registry
        {
            get
            {
                EnsureInitialized();
                return _Registry;
            }
        }

        /// <summary>
    /// CurseForge 源当前是否可用（未配置 API Key 时为 False）。
    /// 门面自身出错时按「可用」处理，避免因可用性探测失败而影响正常搜索。
    /// </summary>
        public static bool CurseForgeAvailable
        {
            get
            {
                try
                {
                    return (bool)Registry.Get(DlPlatforms.CurseForge)?.IsAvailable;
                }
                catch (Exception ex)
                {
                    Logger.Warn(ex, "探测 CurseForge 源可用性失败，按可用处理");
                    return true;
                }
            }
        }

        /// <summary>
    /// 降级提示文案；无降级时返回 Nothing。可直接展示在 UI 上。
    /// </summary>
        public static string DegradationNotice
        {
            get
            {
                if (CurseForgeAvailable)
                    return null;
                return DlRegistry.CurseForgeDisabledNotice;
            }
        }

        /// <summary>
    /// 首次使用 CurseForge 源时确保 Key 可用：
    /// 环境变量或注册表已有 Key 时直接返回 True；都没有时引导用户前往 CurseForge 官方控制台申请，
    /// 粘贴后写入本机注册表并立即生效（无需重启）。之后每次启动只读注册表，不再弹窗。
    /// <para/>
    /// 弹窗依赖主窗体，因此只在 UI 线程执行；后台线程调用时直接返回 False，由调用方按降级路径处理。
    /// </summary>
    /// <param name="Interactive">为 False 时只做可用性判断，不弹窗。</param>
    /// <param name="ForcePrompt">为 True 时即使已有 Key 也重新引导（用于设置页「更换密钥」）。</param>
    public static bool EnsureCurseForgeKey(bool Interactive = true, bool ForcePrompt = false)
        {
            try
            {
                if (CurseForgeAvailable && !ForcePrompt)
                    return true;
                if (!Interactive)
                    return false;
                if (!ForcePrompt && _KeyPromptDismissedThisRun)
                    return false;
                if (!ModBase.RunInUi())
                {
                    Logger.Warn("非 UI 线程请求配置 CurseForge API Key，已跳过引导");
                    return false;
                }
                int Choice = ModMain.MyMsgBox(
                    "CurseForge 官方要求每个第三方工具单独申请 API Key，无法由启动器自动签发。" + Environment.NewLine +
                    "首次启用该源需要配置一次：点下方「前往申请」登录后创建 Key，再粘贴回来即可。" + Environment.NewLine +
                    "Key 只保存在本机注册表，之后每次启动自动读取，不会再提示。",
                    "配置 CurseForge API Key", "前往申请", "暂不配置", HighLight: true);
                if (Choice != 1)
                {
                    _KeyPromptDismissedThisRun = true;
                    Logger.Info("用户暂不配置 CurseForge API Key，本次继续使用 Modrinth 源");
                    return false;
                }
                ModBase.OpenWebsite("https://console.curseforge.com/");
                for (int Attempt = 1; Attempt <= 3; Attempt++)
                {
                    string Key = ModMain.MyMsgBoxInput(
                        "填写 CurseForge API Key",
                        "在刚打开的页面登录后创建 API Key，把 x-api-key 粘贴到下方。" + Environment.NewLine +
                        $"Key 仅保存在本机注册表（HKCU\\Software\\{ModSecret.RegFolder}），不会上传或写入日志。",
                        HintText: "粘贴 x-api-key", Button1: "保存");
                    if (string.IsNullOrWhiteSpace(Key))
                        return false; // 取消
                    if (!CurseForgeKeyStore.IsPlausible(Key))
                    {
                        ModMain.MyMsgBox("粘贴的内容不像有效的 API Key（长度应在 8~128 之间且不含空白），请重新复制后再试。", "Key 格式不正确", "重新填写", IsWarn: true);
                        continue;
                    }
                    if (ApplyCurseForgeKey(Key))
                        return true;
                    ModMain.MyMsgBox("API Key 保存失败，可能是注册表无写入权限。本次仍使用 Modrinth 源。", "保存失败", IsWarn: true);
                    return false;
                }
                return false;
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "引导配置 CurseForge API Key 失败", LogBehavior.Toast);
                return false;
            }
        }

        /// <summary>
        /// 应用一个新 Key：写入注册表 → 更新内存缓存与请求签名选项 → 返回 CF 源当前是否可用。
        /// 不写环境变量，后续启动从注册表读取。
        /// </summary>
        public static bool ApplyCurseForgeKey(string Key)
        {
            if (!CurseForgeKeyStore.IsPlausible(Key))
                return false;
            string Trimmed = Key.Trim();
            if (!CurseForgeKeyStore.Save(Trimmed))
                return false;
            ModSecret.CurseForgeAPIKey = Trimmed;
            EnsureInitialized();
            // Provider 与 HttpResourceApi 持有的是同一个 options 实例，改字段即可即时生效
            var Options = Download.ResourceSigningOptions.Default;
            if (Options is not null)
            {
                Options.CurseForgeApiKey = Trimmed;
                Options.UserAgent = $"PCL2/{ModBase.VersionBaseName}.{(int)ModBase.BuildType}";
                Options.Referer = $"http://{ModBase.VersionCode}.open.pcl2.server/";
            }
            else
            {
                Download.ResourceSigningOptions.Default = new Download.ResourceSigningOptions()
                {
                    UserAgent = $"PCL2/{ModBase.VersionBaseName}.{(int)ModBase.BuildType}",
                    Referer = $"http://{ModBase.VersionCode}.open.pcl2.server/",
                    CurseForgeApiKey = Trimmed
                };
            }
            Logger.Info("CurseForge API Key 已生效，无需重启");
            _KeyPromptDismissedThisRun = false;
            return CurseForgeAvailable;
        }

        /// <summary>
        /// 清除本机注册表中的 Key（环境变量仍优先；存在环境变量时 CF 源继续可用）。
        /// </summary>
        public static void ClearCurseForgeKey()
        {
            _KeyPromptDismissedThisRun = false;
            CurseForgeKeyStore.Clear();
            string Remaining = CurseForgeKeyStore.Resolve() ?? "";
            ModSecret.CurseForgeAPIKey = Remaining;
            EnsureInitialized();
            if (Download.ResourceSigningOptions.Default is not null)
                Download.ResourceSigningOptions.Default.CurseForgeApiKey = string.IsNullOrWhiteSpace(Remaining) ? null : Remaining;
            Logger.Info(string.IsNullOrWhiteSpace(Remaining) ? "CurseForge 源已停用（Key 已清除）" : "已清除注册表 Key，但仍检测到环境变量中的 Key");
        }


        /// <summary>
    /// 把「用户期望的源」收敛为「实际可用的源」。
    /// </summary>
    /// <param name="Requested">用户选择的源，可能包含不可用的 CurseForge。</param>
    /// <param name="Notice">输出：因降级产生的提示文案；无降级时为 Nothing。</param>
        public static ResourcePlatforms ResolveSources(ResourcePlatforms Requested, ref string Notice)
        {
            Notice = null;
            try
            {
                var Resolved = Registry.ResolveSources((DlPlatforms)(int)Requested, out Notice);
                return (ResourcePlatforms)(int)Resolved;
            }
            catch (Exception ex)
            {
                // 可用性判断失败不应中断搜索：原样放行，由既有的网络错误提示兜底
                Logger.Warn(ex, "收敛资源源失败，按原选择处理");
                return Requested;
            }
        }

    }
}