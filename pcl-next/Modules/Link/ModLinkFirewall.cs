using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using MeloongCore;

namespace PCL
{

    /// <summary>本机 Windows 防火墙与「本程序放行规则」的状态报告。</summary>
    public sealed class FirewallReport
    {
        /// <summary>COM 查询是否成功（极少数系统上 HNetCfg.FwPolicy2 不可用）。</summary>
        public bool Available;
        /// <summary>当前活动配置文件的位掩码：1=域，2=私有，4=公用。</summary>
        public int CurrentProfiles;
        /// <summary>各配置文件是否开启防火墙。</summary>
        public bool DomainEnabled;
        public bool PrivateEnabled;
        public bool PublicEnabled;
        /// <summary>本程序为该端口创建过的放行规则是否存在。</summary>
        public bool OurRuleExists;
        /// <summary>该规则的名字（不存在时为将要使用的名字）。</summary>
        public string OurRuleName = "";
        /// <summary>当前进程是否以管理员身份运行（加规则需要）。</summary>
        public bool Elevated;
        /// <summary>失败原因或补充说明。</summary>
        public string Detail = "";

        /// <summary>当前活动配置文件的名称。</summary>
        public string CurrentProfileName
        {
            get
            {
                if (CurrentProfiles == 0)
                    return "未知";
                var names = new System.Collections.Generic.List<string>();
                if ((CurrentProfiles & 1) != 0) names.Add("域");
                if ((CurrentProfiles & 2) != 0) names.Add("私有");
                if ((CurrentProfiles & 4) != 0) names.Add("公用");
                return string.Join("+", names);
            }
        }

        /// <summary>当前活动配置文件是否开着防火墙——只有这个才决定会不会拦。</summary>
        public bool CurrentProfileEnabled
        {
            get
            {
                if ((CurrentProfiles & 1) != 0 && DomainEnabled) return true;
                if ((CurrentProfiles & 2) != 0 && PrivateEnabled) return true;
                if ((CurrentProfiles & 4) != 0 && PublicEnabled) return true;
                return false;
            }
        }

        /// <summary>当前是否处于「公用网络」——家用 Wi-Fi 被识别成公用是最常见的坑。</summary>
        public bool PublicActive
        {
            get { return (CurrentProfiles & 4) != 0; }
        }

        public override string ToString()
        {
            if (!Available)
                return "防火墙：无法查询（" + Detail + "）";
            return "防火墙：" + CurrentProfileName + "配置文件"
                   + (CurrentProfileEnabled ? "开启" : "关闭")
                   + "（域=" + (DomainEnabled ? "开" : "关")
                   + " 私有=" + (PrivateEnabled ? "开" : "关")
                   + " 公用=" + (PublicEnabled ? "开" : "关") + "）"
                   + "，本程序规则=" + (OurRuleExists ? "已存在" : "不存在")
                   + "，管理员=" + (Elevated ? "是" : "否");
        }
    }

    /// <summary>
    /// 本机 Windows 防火墙的读取与放行（Phase 4）。
    /// <para>
    /// <b>为什么只查「自己的规则」而不去判断「端口是否已被别的规则放行」</b>：Windows 防火墙的规则可以按程序、
    /// 按包容器（UWP）、按服务、按 profile、按协议组合，一条「所有端口 + 所有程序」的允许规则在列表里
    /// 看起来像是放行了 25565，实际因为限定了包标识或程序而对 <c>java.exe</c> 无效。系统里这种规则有几十条，
    /// 任何基于「有没有 Any 规则」的推断都会给出假阳性——而假阳性比不判断更糟（用户以为通了，实际进不来）。
    /// 因此本模块只回答一个能 100% 确定的问题：<b>我们为该端口建的那条规则在不在</b>。
    /// </para>
    /// <para>
    /// 读规则走 COM（<c>HNetCfg.FwPolicy2</c>），不需要管理员权限；加/删规则走 <c>netsh</c>，需要提权。
    /// </para>
    /// </summary>
    public static class ModLinkFirewall
    {

        #region 常量

        /// <summary>规则名前缀。刻意用纯 ASCII——<c>netsh</c> 按控制台代码页接收参数，中文规则名在部分系统上会变成乱码。</summary>
        public const string RulePrefix = "PCL-Next Inbound TCP ";

        private const int ProfileDomain = 1;
        private const int ProfilePrivate = 2;
        private const int ProfilePublic = 4;

        #endregion

        #region 规则名与命令

        /// <summary>该端口对应的规则名。</summary>
        public static string RuleNameFor(int port)
        {
            return RulePrefix + port;
        }

        /// <summary>可直接粘贴到管理员命令行执行的放行命令。</summary>
        public static string AddCommand(int port)
        {
            return "netsh advfirewall firewall add rule name=\"" + RuleNameFor(port) + "\" "
                   + "dir=in action=allow protocol=TCP localport=" + port
                   + " profile=any enable=yes";
        }

        /// <summary>回滚：删掉本程序加的规则。</summary>
        public static string DeleteCommand(int port)
        {
            return "netsh advfirewall firewall delete rule name=\"" + RuleNameFor(port) + "\"";
        }

        #endregion

        #region 查询

        /// <summary>当前进程是否管理员。</summary>
        public static bool IsElevated
        {
            get
            {
                try
                {
                    using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
                    {
                        var principal = new WindowsPrincipal(identity);
                        return principal.IsInRole(WindowsBuiltInRole.Administrator);
                    }
                }
                catch
                {
                    return false;
                }
            }
        }

        /// <summary>
        /// 读取防火墙状态与该端口的放行规则。
        /// <para>任何一步失败都返回 <c>Available=false</c> 并带上原因，调用方据此降级为「无法判断」，不要当成「没被拦」。</para>
        /// </summary>
        public static FirewallReport Inspect(int port)
        {
            var report = new FirewallReport
            {
                OurRuleName = RuleNameFor(port),
                Elevated = IsElevated
            };

            object policy = null;
            Type policyType = null;
            string step = "Type.GetTypeFromProgID";
            try
            {
                policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
                if (policyType == null)
                {
                    report.Detail = "系统没有注册 HNetCfg.FwPolicy2（防火墙服务可能被禁用）";
                    return report;
                }
                step = "Activator.CreateInstance";
                policy = Activator.CreateInstance(policyType);
                if (policy == null)
                {
                    report.Detail = "无法创建防火墙策略对象";
                    return report;
                }

                step = "CurrentProfileTypes";
                report.CurrentProfiles = ToInt(GetProperty(policyType, policy, "CurrentProfileTypes"));
                step = "FirewallEnabled(域)";
                report.DomainEnabled = ToBool(GetProperty(policyType, policy, "FirewallEnabled", ProfileDomain));
                step = "FirewallEnabled(私有)";
                report.PrivateEnabled = ToBool(GetProperty(policyType, policy, "FirewallEnabled", ProfilePrivate));
                step = "FirewallEnabled(公用)";
                report.PublicEnabled = ToBool(GetProperty(policyType, policy, "FirewallEnabled", ProfilePublic));
                report.Available = true;
            }
            catch (Exception ex)
            {
                report.Detail = "步骤[" + step + "]：" + Describe(ex);
                Logger.Warn(ex, "[Firewall] 读取防火墙状态失败（" + step + "）");
                return report;
            }
            finally
            {
                Release(policy);
            }

            // 规则存在性：按名字直查，不遍历全表（673 条规则遍历要 300ms+，且无法判断语义）
            object rules = null;
            Type rulesType = null;
            step = "Rules";
            try
            {
                rulesType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
                object policy2 = Activator.CreateInstance(rulesType);
                step = "Rules 属性";
                rules = GetProperty(rulesType, policy2, "Rules");
                if (rules == null)
                {
                    report.Detail = "无法读取规则集合";
                    return report;
                }
                rulesType = rules.GetType();
                step = "Rules.Item";
                object rule = Invoke(rulesType, rules, "Item", RuleNameFor(port));
                report.OurRuleExists = rule != null;
                Release(rule);
            }
            catch (TargetInvocationException ex)
            {
                // 找不到规则时 COM 会抛「找不到元素」，这是正常分支，不是错误
                if (!IsNotFound(ex.InnerException ?? ex))
                {
                    report.Detail = "查询规则失败（" + step + "）：" + Describe(ex);
                    Logger.Warn(ex, "[Firewall] 查询规则失败（" + step + "）");
                }
            }
            catch (Exception ex)
            {
                if (!IsNotFound(ex))
                    report.Detail = "查询规则失败（" + step + "）：" + Describe(ex);
            }
            finally
            {
                Release(rules);
            }

            return report;
        }

        #endregion

        #region 自校验

        /// <summary>
        /// 验证「按名字反查规则」这套机制本身是否可用（<b>只读，不修改任何规则</b>）。
        /// <para>
        /// 必须传一个<b>确实存在</b>的规则名进来：<c>INetFwRules</c> 只支持按名字取值，
        /// 传数字索引会得到「找不到元素」（DISP_E_MEMBERNOTFOUND 之外的 0x80070002），
        /// 所以无法「取第一条再反查」。名字由调用方从别处获得（自检里用系统里已知的规则名）。
        /// </para>
        /// </summary>
        internal static string VerifyLookup(string ruleName)
        {
            if (string.IsNullOrWhiteSpace(ruleName))
                return "反查自校验：未提供已知规则名，跳过";

            object policy = null;
            object rules = null;
            try
            {
                Type policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2");
                if (policyType == null)
                    return "反查自校验：系统没有注册 HNetCfg.FwPolicy2";
                policy = Activator.CreateInstance(policyType);
                rules = GetProperty(policyType, policy, "Rules");
                if (rules == null)
                    return "反查自校验：无法读取规则集合";

                Type rulesType = rules.GetType();
                int count = ToInt(GetProperty(rulesType, rules, "Count"));

                object hit = Invoke(rulesType, rules, "Item", ruleName);
                bool found = hit != null;
                string actual = "";
                if (found)
                {
                    actual = Convert.ToString(GetProperty(hit.GetType(), hit, "Name")) ?? "";
                    Release(hit);
                }

                object missing = null;
                try
                {
                    missing = Invoke(rulesType, rules, "Item", "__pcl_no_such_rule__");
                }
                catch (Exception ex) when (IsNotFound(ex) || IsNotFound(ex.InnerException))
                {
                    missing = null;
                }
                bool missingIsNull = missing == null;
                Release(missing);

                return "反查自校验：" + (found && missingIsNull ? "通过" : "失败")
                       + "（规则总数 " + count
                       + "，「" + ruleName + "」" + (found ? "命中，实际名 " + actual : "未命中")
                       + "；不存在的名字" + (missingIsNull ? "正确返回空" : "竟返回了对象") + "）";
            }
            catch (Exception ex)
            {
                return "反查自校验：异常 " + Describe(ex);
            }
            finally
            {
                Release(rules);
                Release(policy);
            }
        }

        #endregion

        #region 放行

        /// <summary>
        /// 添加放行规则（幂等）。<b>必须已提权</b>，未提权时直接返回 false 并给出命令，不尝试弹 UAC
        /// （自检与后台场景不能弹窗）。
        /// </summary>
        public static bool EnsureAllow(int port, out string detail)
        {
            if (!IsElevated)
            {
                detail = "需要管理员权限，请以管理员身份运行，或手动执行：" + AddCommand(port);
                return false;
            }

            if (Inspect(port).OurRuleExists)
            {
                detail = "规则已存在（" + RuleNameFor(port) + "），无需重复添加";
                return true;
            }

            if (!RunNetsh("advfirewall firewall add rule name=\"" + RuleNameFor(port) + "\" "
                          + "dir=in action=allow protocol=TCP localport=" + port
                          + " profile=any enable=yes", out string output))
            {
                detail = "添加规则失败：" + output;
                return false;
            }

            // 加完必须复查：netsh 返回 0 也可能因为策略冲突实际没生效
            if (!Inspect(port).OurRuleExists)
            {
                detail = "命令已执行但规则未出现，可能被组策略覆盖：" + output;
                return false;
            }

            detail = "已添加放行规则：" + RuleNameFor(port);
            return true;
        }

        /// <summary>删除本程序添加的规则（回滚用），需要提权。</summary>
        public static bool RemoveAllow(int port, out string detail)
        {
            if (!IsElevated)
            {
                detail = "需要管理员权限，请手动执行：" + DeleteCommand(port);
                return false;
            }
            bool ok = RunNetsh("advfirewall firewall delete rule name=\"" + RuleNameFor(port) + "\"", out string output);
            detail = ok ? "已删除规则：" + RuleNameFor(port) : "删除失败：" + output;
            return ok;
        }

        #endregion

        #region 文案

        /// <summary>按报告给出一句可执行的建议。</summary>
        public static string Advice(FirewallReport report, int port)
        {
            if (!report.Available)
                return "无法读取防火墙状态（" + report.Detail + "），无法判断是否被拦，建议手动确认入站规则。";

            if (!report.CurrentProfileEnabled)
                return "当前" + report.CurrentProfileName + "配置文件防火墙是关闭的，防火墙不会是拦截原因。";

            if (report.OurRuleExists)
                return "本端口已有放行规则（" + report.OurRuleName + "），若外网仍进不来，问题在光猫或运营商侧。";

            string tip = "当前" + report.CurrentProfileName + "配置文件防火墙开启，且没有为本端口添加放行规则，"
                         + "这是外网进不来的第一嫌疑。";
            if (report.PublicActive)
                tip += "注意当前处于「公用网络」，公用配置文件的默认策略最严，家用 Wi-Fi 被识别成公用是常见情况。";
            return tip + "放行命令：" + AddCommand(port);
        }

        #endregion

        #region 工具

        private static bool RunNetsh(string arguments, out string output)
        {
            output = "";
            try
            {
                string netsh = Path.Combine(Environment.SystemDirectory ?? @"C:\Windows\System32", "netsh.exe");
                if (!File.Exists(netsh))
                    netsh = "netsh.exe";

                var info = new ProcessStartInfo(netsh, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using (Process process = Process.Start(info))
                {
                    if (process == null)
                        return false;
                    output = (process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd()).Trim();
                    if (!process.WaitForExit(15000))
                    {
                        try { process.Kill(); } catch { }
                        output = "netsh 执行超时";
                        return false;
                    }
                    return process.ExitCode == 0;
                }
            }
            catch (Exception ex)
            {
                output = ex.GetType().Name + "：" + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 读属性。<c>FirewallEnabled</c> 在 COM 里是<b>带参数的属性</b>而不是方法，
        /// 用 <c>InvokeMethod</c> 调它会得到 DISP_E_MEMBERNOTFOUND（0x80020003）——这是个很隐蔽的坑。
        /// </summary>
        private static object GetProperty(Type type, object target, string name, params object[] args)
        {
            return type.InvokeMember(name, BindingFlags.GetProperty, null, target, args);
        }

        private static object Invoke(Type type, object target, string name, params object[] args)
        {
            return type.InvokeMember(name, BindingFlags.InvokeMethod, null, target, args);
        }

        private static int ToInt(object value)
        {
            try { return value == null ? 0 : Convert.ToInt32(value); }
            catch { return 0; }
        }

        private static bool ToBool(object value)
        {
            try { return value != null && Convert.ToBoolean(value); }
            catch { return false; }
        }

        /// <summary>把异常链展开成一行——COM 的真实原因几乎总在内层，只打外层会得到毫无信息量的「目标调用引发异常」。</summary>
        private static string Describe(Exception ex)
        {
            var parts = new System.Collections.Generic.List<string>();
            Exception cur = ex;
            int depth = 0;
            while (cur != null && depth < 5)
            {
                parts.Add(cur.GetType().Name + "：" + cur.Message
                          + (cur.HResult != 0 ? $"（HRESULT 0x{cur.HResult:X8}）" : ""));
                cur = cur.InnerException;
                depth++;
            }
            return string.Join(" → ", parts);
        }

        /// <summary>「找不到元素」在 COM 里表现为 <c>FileNotFoundException</c> 或 HRESULT 0x80070002。</summary>
        private static bool IsNotFound(Exception ex)
        {
            if (ex == null)
                return false;
            if (ex is FileNotFoundException)
                return true;
            int code = ex.HResult & 0xFFFF;
            return code == 2; // ERROR_FILE_NOT_FOUND
        }

        private static void Release(object comObject)
        {
            if (comObject == null || !System.Runtime.InteropServices.Marshal.IsComObject(comObject))
                return;
            try { System.Runtime.InteropServices.Marshal.ReleaseComObject(comObject); }
            catch { }
        }

        #endregion
    }
}
