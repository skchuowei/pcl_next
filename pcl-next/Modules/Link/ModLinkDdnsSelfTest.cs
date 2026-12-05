using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MeloongCore;

namespace PCL
{

    /// <summary>
    /// IPv6 DDNS 自检（<c>--link-ipv6-ddns-test</c>）。
    /// <para>
    /// 三种运行形态：
    /// ① <b>无配置</b>：只做配置解析与「将要发的请求」结构校验，不联网（CI 与离线环境可用）；
    /// ② <b>配了服务商但不带写权限</b>：只读一次记录，确认鉴权与 zone/记录名正确；
    /// ③ <b>完整配置</b>：按真实地址走一遍发布，再跑第二遍验证幂等（第二次应报「无需更新」）。
    /// </para>
    /// <para>
    /// 建议对着本地 <c>tools/ipv6-probe/ddns_mock.py</c> 跑，避免把测试写入真实 DNS。
    /// </para>
    /// </summary>
    internal static class ModLinkDdnsSelfTest
    {

        public static void Run()
        {
            var lines = new List<string>();
            lines.Add("IPv6 DDNS 自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            try
            {
                RunCore(lines).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                lines.Add("[!] 自检未捕获异常：" + ex);
                Logger.Warn(ex, "[DdnsTest] 自检异常");
            }
            finally
            {
                Write(lines);
            }
        }

        private static async Task RunCore(List<string> lines)
        {
            // [0] 配置解析
            DdnsConfig config = ModLinkDdns.LoadConfig();
            lines.Add($"[0] 配置：{config}");
            lines.Add($"[0] 可用性：IsUsable={config.IsUsable}（provider={config.Provider}，record={config.RecordName}）");
            lines.Add($"[0] 配置文件路径：{ModLinkDdns.ConfigPath}（存在={File.Exists(ModLinkDdns.ConfigPath)}）");

            if (!config.IsUsable)
            {
                lines.Add("[1] 结论：配置不完整，仅做结构校验，不发起任何网络请求");
                lines.AddRange(DescribeRequestShape(config));
                lines.Add("[2] 结束：填入 PCL_DDNS_* 环境变量或 ipv6-ddns.json 后可跑真实发布");
                return;
            }

            // [1] 取当前要发布的地址
            Ipv6AddressInfo best = ModLinkIpv6.Pick();
            string overrideAddress = Environment.GetEnvironmentVariable("PCL_DDNS_TEST_ADDRESS") ?? "";
            string address = !string.IsNullOrWhiteSpace(overrideAddress)
                ? overrideAddress.Trim()
                : best?.Address;

            lines.Add($"[1] 发布目标：{(string.IsNullOrEmpty(address) ? "(无)" : address)}"
                      + (string.IsNullOrWhiteSpace(overrideAddress) ? "" : "（测试覆写）"));

            if (string.IsNullOrEmpty(address))
            {
                lines.Add("[1] 本机没有可发布的公网地址，跳过发布测试");
                lines.AddRange(DescribeRequestShape(config));
                return;
            }

            // [2] 第一次发布
            ModLinkDdns.Configure(config);
            DdnsResult first = await ModLinkDdns.PublishAsync(address).ConfigureAwait(false);
            lines.Add("[2] 第一次发布：" + first);

            // [3] 第二次发布，验证幂等（同一地址不应再发写请求）
            DdnsResult second = await ModLinkDdns.PublishAsync(address).ConfigureAwait(false);
            lines.Add("[3] 第二次发布：" + second
                      + (second.Ok && !second.Changed ? "（幂等成立）" : "（幂等未成立，可能每次都在写请求）"));

            // [4] 拒绝非公网地址
            DdnsResult rejected = await ModLinkDdns.PublishAsync("fd00::1").ConfigureAwait(false);
            lines.Add("[4] 非公网地址守卫：" + (!rejected.Ok ? "生效（" + rejected.Detail + "）" : "失效！"));

            // [5] 状态摘要
            lines.Add("[5] 运行状态：");
            foreach (string line in ModLinkDdns.Describe().Split('\n'))
                lines.Add("    " + line.TrimEnd('\r'));

            // [6] 结论
            bool ok = first.Ok && second.Ok && !rejected.Ok;
            lines.Add("[6] 结论：" + (ok ? "DDNS 发布链路可用" : "存在失败项，见上文"));
        }

        /// <summary>无配置时打印将要发出的请求形状，用于人工核对字段是否齐全。</summary>
        private static List<string> DescribeRequestShape(DdnsConfig config)
        {
            var lines = new List<string> { "[*] 请求形状（不含凭据）：" };
            switch (config.Provider)
            {
                case DdnsProviderKind.Cloudflare:
                    lines.Add("    GET  {api}/zones?name=<zone>                    → 取 zone id");
                    lines.Add("    GET  {api}/zones/<id>/dns_records?type=AAAA&name=<record>");
                    lines.Add("    PUT  {api}/zones/<id>/dns_records/<rid>  {type,name,content,proxied:false,ttl}");
                    lines.Add("    POST {api}/zones/<id>/dns_records         （记录不存在时新建）");
                    lines.Add("    注意：proxied 必须为 false，橙云会拦掉 MC 的原始 TCP");
                    break;
                case DdnsProviderKind.Dnspod:
                    lines.Add("    POST {api}/Record.List   login_token,domain,sub_domain,record_type=AAAA");
                    lines.Add("    POST {api}/Record.Modify / Record.Create  value=<新地址>,record_line=默认");
                    break;
                case DdnsProviderKind.Aliyun:
                    lines.Add("    GET  {api}/?Action=DescribeSubDomainRecords&SubDomain=<record>&Type=AAAA&署名=HMAC-SHA1");
                    lines.Add("    GET  {api}/?Action=UpdateDomainRecord / AddDomainRecord&RR=<rr>&Value=<新地址>");
                    lines.Add("    时间戳必须是 UTC 且格式为 yyyy-MM-ddTHH:mm:ssZ，否则签名必失败");
                    break;
                default:
                    lines.Add("    服务商未指定，无法生成请求形状");
                    break;
            }
            lines.Add("    三者共同点：只写 AAAA，TTL 由配置决定，凭据不进日志");
            return lines;
        }

        private static void Write(List<string> lines)
        {
            try
            {
                DirectoryUtils.Create(Paths.Base + @"PCL\");
                File.WriteAllText(Paths.Base + @"PCL\link-ipv6-ddns-test.txt",
                    string.Join("\r\n", lines), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[DdnsTest] 报告写入失败");
            }
            foreach (string line in lines) Logger.Info("[DdnsTest] " + line);
        }
    }
}