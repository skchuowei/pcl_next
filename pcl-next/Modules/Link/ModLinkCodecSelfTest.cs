using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using MeloongCore;

namespace PCL
{

    /// <summary>
    /// 邀请码格式自检（<c>--link-code-test</c>，纯离线，不联网也不下载）。
    /// <para>
    /// 验证四件事：新格式能往返、旧格式仍能解析、批量生成不重复、非法码被拒绝。
    /// 这几条任一失守都会让「房间看起来建好了但好友加不进来」，而那种故障最难从日志看出来。
    /// </para>
    /// </summary>
    public static class ModLinkCodecSelfTest
    {

        public static void Run()
        {
            List<string> lines = new List<string>();
            lines.Add("邀请码格式自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            try
            {
                RunCore(lines);
            }
            catch (Exception ex)
            {
                lines.Add("[!] 自检未捕获异常：" + ex);
                Logger.Warn(ex, "[LinkCodeTest] 自检异常");
            }
            finally
            {
                Write(lines);
            }
        }

        private static void RunCore(List<string> lines)
        {
            // 1) 新格式往返
            (string name, string secret, string prefix) = ModLinkCodec.NewIdentity();
            string code = ModLinkCodec.Build(name, secret, prefix);
            ModLinkCodec.CodeInfo info = ModLinkCodec.Parse(code);
            lines.Add($"[1] 新码 {code}：Name={info.Name} Secret={info.Secret} Prefix={info.Prefix} Legacy={info.IsLegacy} Port={info.Port}");
            lines.Add($"[2] 段长 {name.Length}/{secret.Length}/{prefix.Length}，network-secret 长度 {info.FullSecret.Length}（期望 {ModLinkCodec.SecretLength + ModLinkCodec.PrefixLength}）");
            lines.Add($"[3] 前缀为十六进制：{IsHex(info.Prefix)}，FullSecret = {info.FullSecret}");
            lines.Add($"[4] 地址：{info.FullNetworkName}");

            // 2) 旧格式仍然可解析（历史邀请码不能失效）
            ModLinkCodec.CodeInfo legacy = ModLinkCodec.Parse("K7M3Q9XZB-3HTRA-63C5");
            lines.Add($"[5] 旧码解析：Name={legacy.Name} Secret={legacy.Secret} Legacy={legacy.IsLegacy} Port={legacy.Port}（期望 25541/0x63C5）");
            lines.Add($"[6] 旧码 FullSecret 长度 {legacy.FullSecret.Length}（期望 {ModLinkCodec.SecretLength}）");

            // 3) 批量生成不重复
            HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < 3000; i++)
            {
                (string n, string s, string p) = ModLinkCodec.NewIdentity();
                seen.Add(ModLinkCodec.Build(n, s, p));
            }
            lines.Add($"[7] 生成 3000 张码，唯一 {seen.Count} 张：{seen.Count == 3000}");

            // 4) 非法码必须被拒绝，否则会连到一个不存在的网络
            lines.Add($"[8] 前缀非十六进制被拒绝：{Rejects("AAAAA-BBBBB-ZZZZZZZZ")}");
            lines.Add($"[9] 网名长度不对被拒绝：{Rejects("AAAA-BBBBB-12345678")}");
            lines.Add($"[10] 段数不对被拒绝：{Rejects("AAAAA-BBBBB")}");
            lines.Add($"[11] 密钥含歧义字符被拒绝：{Rejects("AAAAA-BBB0B-12345678")}");
            lines.Add($"[12] 安全模式标记大小写无关且只接受 S：{Rejects("AAAAA-BBBBB-12345678-X")}");

            // 5) 安全模式尾段往返
            (string sn, string ss, string sp) = ModLinkCodec.NewIdentity();
            string secureCode = ModLinkCodec.Build(sn, ss, sp, true);
            ModLinkCodec.CodeInfo secureInfo = ModLinkCodec.Parse(secureCode);
            lines.Add($"[13] 安全模式码 {secureCode}：SecureMode={secureInfo.SecureMode}（期望 True），FullSecret 长度 {secureInfo.FullSecret.Length}");
            ModLinkCodec.CodeInfo plainInfo = ModLinkCodec.Parse(ModLinkCodec.Build(sn, ss, sp));
            lines.Add($"[14] 普通码不带安全模式：SecureMode={plainInfo.SecureMode}（期望 False）");

            // 6) 熵估算：给后续评估密钥强度留个可核对的数
            double bits = ModLinkCodec.SecretLength * Math.Log(31, 2) + ModLinkCodec.PrefixLength * 4;
            lines.Add($"[15] network-secret 熵约 {bits:0.0} bit（5 位 31 字符集 + 8 位十六进制）");
        }

        private static bool IsHex(string text)
        {
            foreach (char c in text)
            {
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!ok)
                    return false;
            }
            return true;
        }

        private static bool Rejects(string code)
        {
            try
            {
                ModLinkCodec.Parse(code);
                return false;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }

        private static void Write(List<string> lines)
        {
            try
            {
                Directory.CreateDirectory(Paths.Base + @"PCL\");
                File.WriteAllText(Paths.Base + @"PCL\link-code-test.txt",
                    string.Join("\r\n", lines), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[LinkCodeTest] 报告写入失败");
            }
            foreach (string line in lines)
                Logger.Info("[LinkCodeTest] " + line);
        }

    }
}
