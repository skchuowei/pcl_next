using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MeloongCore;

namespace PCL
{

    /// <summary>
    /// 联机资源对比自检（<c>--link-sync-test</c>，纯离线）。
    /// <para>
    /// 造两个临时实例目录，故意摆出「相同 / 内容不同 / 房主有本地无 / 本地有房主无」四种情况，
    /// 断言对比结果各归各位。这条链路一旦算错，用户会照着一份错的清单去补文件，
    /// 比完全没有清单更糟 —— 所以每个分类的数量都必须精确断言。
    /// </para>
    /// </summary>
    public static class ModLinkSyncSelfTest
    {

        public static void Run()
        {
            List<string> lines = new List<string>();
            lines.Add("联机资源对比自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            string tempRoot = null;
            try
            {
                tempRoot = Path.Combine(Path.GetTempPath(), "pcl-linksync-" + Guid.NewGuid().ToString("N"));
                RunCore(lines, tempRoot);
            }
            catch (Exception ex)
            {
                lines.Add("[!] 自检未捕获异常：" + ex);
                Logger.Warn(ex, "[LinkSyncTest] 自检异常");
            }
            finally
            {
                if (tempRoot is not null && Directory.Exists(tempRoot))
                {
                    try
                    {
                        Directory.Delete(tempRoot, true);
                    }
                    catch (Exception ex)
                    {
                        lines.Add("[!] 临时目录清理失败（可手动删除）：" + tempRoot + " / " + ex.Message);
                    }
                }
                Write(lines);
            }
        }

        private static void RunCore(List<string> lines, string tempRoot)
        {
            string hostDir = Path.Combine(tempRoot, "host");
            string guestDir = Path.Combine(tempRoot, "guest");
            // 房主：a.jar（两端相同）、b.jar（两端不同）、r.zip（本地缺失）
            WriteFile(Path.Combine(hostDir, "mods", "a.jar"), "AAA");
            WriteFile(Path.Combine(hostDir, "mods", "b.jar"), "BBB");
            WriteFile(Path.Combine(hostDir, "resourcepacks", "r.zip"), "RRR");
            // 加入者：a.jar 相同、b.jar 内容不同、s.zip 本地多余
            WriteFile(Path.Combine(guestDir, "mods", "a.jar"), "AAA");
            WriteFile(Path.Combine(guestDir, "mods", "b.jar"), "BBB2");
            WriteFile(Path.Combine(guestDir, "shaderpacks", "s.zip"), "SSS");

            ModLinkSync.Manifest host = ModLinkSync.Scan(hostDir, "房主实例", "1.20.1 / Fabric");
            lines.Add($"[1] 房主清单文件数 {host.Files.Count}（期望 3）：{string.Join(", ", host.Files.ConvertAll(e => e.Path))}");
            bool hashOk = host.Files.TrueForAll(e => e.Sha256.Length == 64 && e.Sha1.Length == 40);
            lines.Add($"[2] SHA256 长度 64 / SHA1 长度 40：{hashOk}");

            // JSON 往返
            string json = ModLinkSync.ToJson(host);
            ModLinkSync.Manifest parsed = ModLinkSync.ParseJson(json);
            bool roundTrip = parsed.Files.Count == host.Files.Count &&
                             parsed.Files[0].Sha256 == host.Files[0].Sha256 &&
                             parsed.Version == ModLinkSync.ManifestVersion;
            lines.Add($"[3] JSON 往返一致：{roundTrip}（{json.Length} 字符）");

            // 再扫一次，验证缓存路径不会把结果搞坏（第二次必须与第一次完全一致）
            ModLinkSync.Manifest again = ModLinkSync.Scan(hostDir, "房主实例", "1.20.1 / Fabric");
            bool cacheStable = again.Files.Count == host.Files.Count;
            for (int i = 0; i < host.Files.Count && cacheStable; i++)
                cacheStable = again.Files[i].Sha256 == host.Files[i].Sha256;
            lines.Add($"[4] 二次扫描（走哈希缓存）结果一致：{cacheStable}");

            // 对比
            ModLinkSync.Manifest guest = ModLinkSync.Scan(guestDir, "加入者实例", "1.20.1 / Fabric");
            ModLinkSync.Diff diff = ModLinkSync.Compare(host, guest);
            lines.Add($"[5] 一致 {diff.Same.Count}（期望 1）、缺少 {diff.Missing.Count}（期望 1）、不一致 {diff.Changed.Count}（期望 1）、多余 {diff.Extra.Count}（期望 1）");
            lines.Add($"[6] 缺少的是 {string.Join(",", diff.Missing.ConvertAll(e => e.Path))}（期望 resourcepacks/r.zip）");
            lines.Add($"[7] 不一致的是 {string.Join(",", diff.Changed.ConvertAll(p => p[0].Path))}（期望 mods/b.jar）");
            lines.Add($"[8] 多余的是 {string.Join(",", diff.Extra.ConvertAll(e => e.Path))}（期望 shaderpacks/s.zip）");
            lines.Add($"[9] IsClean = {diff.IsClean}（期望 False）");

            // 自比：同一份清单对比自己必须全一致，这是「清单本身没问题」的守门断言
            ModLinkSync.Diff self = ModLinkSync.Compare(host, host);
            lines.Add($"[10] 自己的清单对比自己：一致 {self.Same.Count}、缺少 {self.Missing.Count}、不一致 {self.Changed.Count}、多余 {self.Extra.Count}（期望 {host.Files.Count}/0/0/0）");

            // 非法清单必须被拒，否则阶段 3 会照着坏清单去取文件
            lines.Add($"[11] 版本号不对被拒绝：{Rejects("{\"Version\":99,\"Files\":[]}")}");
            lines.Add($"[12] 路径越界被拒绝：{Rejects("{\"Version\":1,\"Files\":[{\"Path\":\"../evil.jar\",\"Size\":1}]}")}");
            lines.Add($"[13] 空 JSON 被拒绝：{Rejects("")}");
            lines.Add($"[14] 非 JSON 被拒绝：{Rejects("not json")}");
            lines.Add($"[15] 未知范围被拒绝：{Rejects("{\"Version\":1,\"Scope\":\"weird\",\"Files\":[]}")}");

            // 完整实例范围：整合包的键位与 mod 配置就落在这些地方，缺了新建出来的实例会不对劲
            WriteFile(Path.Combine(hostDir, "config", "foo.toml"), "CFG");
            WriteFile(Path.Combine(hostDir, "kubejs", "server_scripts", "main.js"), "JS");
            WriteFile(Path.Combine(hostDir, "options.txt"), "key_keyboard=W");
            ModLinkSync.Manifest full = ModLinkSync.Scan(hostDir, "房主实例", "1.20.1 / Forge", fullGame: true);
            lines.Add($"[16] 完整实例范围文件数 {full.Files.Count}（期望 6）：{string.Join(", ", full.Files.ConvertAll(e => e.Path))}");
            bool hasConfig = full.Files.Exists(e => e.Path == "config/foo.toml") &&
                             full.Files.Exists(e => e.Path == "options.txt") &&
                             full.Files.Exists(e => e.Path == "kubejs/server_scripts/main.js");
            lines.Add($"[17] 含 config / options.txt / kubejs：{hasConfig}；Scope = {full.Scope}（期望 {ModLinkSync.ScopeFull}）");
            ModLinkSync.Manifest fullParsed = ModLinkSync.ParseJson(ModLinkSync.ToJson(full));
            lines.Add($"[18] 完整实例清单 JSON 往返 Scope = {fullParsed.Scope}（期望 full）、文件数 {fullParsed.Files.Count}（期望 6）");
            lines.Add($"[19] 只内容型范围仍不含 config：{!host.Files.Exists(e => e.Path.StartsWith("config/"))}（期望 True）");

            // 直连地址：加密往返 + 错误密钥/篡改必须解不开，否则「内网 IP 不裸奔」就是句空话
            string secret = "B8VQ5SJS5V85c833b3";
            List<string> endpoints = new List<string> { "192.168.1.5:25566", "[2408:8207:1234::1]:25566" };
            string blob = ModLinkSync.SealEndpoints(secret, endpoints);
            List<string> opened = ModLinkSync.OpenEndpoints(secret, blob);
            lines.Add($"[20] 直连地址加密往返：{endpoints.Count == opened.Count && endpoints.SequenceEqual(opened)}（解出 {opened.Count} 条）");
            lines.Add($"[21] 错误密钥被拒绝：{RejectsEndpoints("B8VQ5SJS5V85c833b4", blob)}");
            byte[] raw = Convert.FromBase64String(blob);
            raw[raw.Length - 1] ^= 0x01;
            lines.Add($"[22] 篡改密文被拒绝：{RejectsEndpoints(secret, Convert.ToBase64String(raw))}");
            string emptyBlob = ModLinkSync.SealEndpoints(secret, new string[0]);
            lines.Add($"[23] 空地址集合输出空串：{emptyBlob.Length == 0}，解回 {ModLinkSync.OpenEndpoints(secret, "").Count} 条（期望 0）");
            List<string> local = ModLinkSync.LocalEndpoints();
            bool formatOk = local.TrueForAll(e => e.Contains(':'));
            lines.Add($"[24] 本机可直连地址：{local.Count} 个，格式合法 {formatOk}：{string.Join(", ", local)}");

            // 人眼可读输出（写进报告便于对照）
            lines.Add("");
            lines.Add("—— Describe 输出 ——");
            lines.Add(ModLinkSync.Describe(diff));
        }

        private static void WriteFile(string path, string content)
        {
            string folder = Path.GetDirectoryName(path);
            if (!Directory.Exists(folder))
                Directory.CreateDirectory(folder);
            FileUtils.Write(path, content);
        }

        private static bool Rejects(string json)
        {
            try
            {
                ModLinkSync.ParseJson(json);
                return false;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }

        private static bool RejectsEndpoints(string secret, string blob)
        {
            try
            {
                ModLinkSync.OpenEndpoints(secret, blob);
                return false;
            }
            catch (ArgumentException)
            {
                return true;
            }
        }

        private static void Write(List<string> lines)
        {
            string text = string.Join(Environment.NewLine, lines) + Environment.NewLine;
            try
            {
                FileUtils.Write(ModBase.PathTemp + "link-sync-test.txt", text);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[LinkSyncTest] 报告写入失败");
            }
        }

    }
}
