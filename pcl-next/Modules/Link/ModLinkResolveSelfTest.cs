using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using MeloongCore;

namespace PCL
{

    /// <summary>
    /// 官方渠道反查自检（<c>--link-resolve-test</c>）。
    /// <para>
    /// 全部离线：验的是「指纹是否算得出来、缓存是否一致、响应解析是否防冒充」这几条纯逻辑。
    /// 真正的联网命中率取决于这两个站是否收录该文件，与代码正确性无关，不适合放进自检里当通过条件。
    /// </para>
    /// </summary>
    public static class ModLinkResolveSelfTest
    {

        public static void Run()
        {
            List<string> lines = new List<string>();
            lines.Add("官方渠道反查自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            string tempRoot = null;
            try
            {
                tempRoot = Path.Combine(Path.GetTempPath(), "pcl-linkresolve-" + Guid.NewGuid().ToString("N"));
                RunCore(lines, tempRoot);
            }
            catch (Exception ex)
            {
                lines.Add("[!] 自检未捕获异常：" + ex);
                Logger.Warn(ex, "[LinkResolveTest] 自检异常");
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
            string instDir = Path.Combine(tempRoot, "instance");
            Directory.CreateDirectory(Path.Combine(instDir, "mods"));
            Directory.CreateDirectory(Path.Combine(instDir, "config"));
            byte[] jar = RandomNumberGenerator.GetBytes(16 * 1024);
            File.WriteAllBytes(Path.Combine(instDir, "mods", "a.jar"), jar);
            // 带空白字节，验证「去空白再算指纹」这条口径真的生效
            File.WriteAllBytes(Path.Combine(instDir, "mods", "b.jar"), jar);
            File.WriteAllText(Path.Combine(instDir, "config", "pack.toml"), "x=1\n");

            ModLinkSync.Manifest withPrint = ModLinkSync.Scan(instDir, "instance", fullGame: true, withFingerprint: true);
            ModLinkSync.Manifest withoutPrint = ModLinkSync.Scan(instDir, "instance", fullGame: true);
            List<ModLinkSync.Entry> modsEntries = withPrint.Files.Where(e => e.Path.StartsWith("mods/")).ToList();
            List<ModLinkSync.Entry> configEntries = withPrint.Files.Where(e => e.Path.StartsWith("config/")).ToList();
            lines.Add($"[1] mods 下的文件都带指纹：{modsEntries.Count > 0 && modsEntries.All(e => e.CfFingerprint.HasValue)}（{modsEntries.Count} 个）");
            lines.Add($"[2] config 下的文件不带指纹：{configEntries.All(e => !e.CfFingerprint.HasValue)}");
            lines.Add($"[3] 不开指纹时不计算：{withoutPrint.Files.All(e => !e.CfFingerprint.HasValue)}");

            // 内容相同的两个文件（一个带空白差异）指纹应当相等：CF 口径就是先去掉四类空白
            byte[] padded = jar.Concat(new byte[] { 9, 10, 13, 32 }).ToArray();
            File.WriteAllBytes(Path.Combine(instDir, "mods", "b.jar"), padded);
            ModLinkSync.Manifest again = ModLinkSync.Scan(instDir, "instance", fullGame: true, withFingerprint: true);
            ModLinkSync.Entry a = again.Files.First(e => e.Path == "mods/a.jar");
            ModLinkSync.Entry b = again.Files.First(e => e.Path == "mods/b.jar");
            lines.Add($"[4] 尾部空白不影响指纹：{a.CfFingerprint == b.CfFingerprint}（{a.CfFingerprint}）");

            ModLinkSync.Manifest cached = ModLinkSync.Scan(instDir, "instance", fullGame: true, withFingerprint: true);
            lines.Add($"[5] 二次扫描（走缓存）指纹一致：{cached.Files.First(e => e.Path == "mods/a.jar").CfFingerprint == a.CfFingerprint}");

            string json = ModLinkSync.ToJson(again);
            ModLinkSync.Manifest roundTrip = ModLinkSync.ParseJson(json);
            ModLinkSync.Entry rt = roundTrip.Files.First(e => e.Path == "mods/a.jar");
            lines.Add($"[6] JSON 往返保留指纹：{rt.CfFingerprint == a.CfFingerprint}");

            // 清单里没有指纹字段也要能读（旧清单 / 加入者自己写的清单）
            string noPrintJson = ModLinkSync.ToJson(withoutPrint);
            ModLinkSync.Manifest legacy = ModLinkSync.ParseJson(noPrintJson);
            lines.Add($"[7] 缺指纹字段的清单可读：{legacy.Files.All(e => !e.CfFingerprint.HasValue)}，文件数 {legacy.Files.Count}");

            // Modrinth 响应解析：只认「文件自身 sha1 与查询键一致」的那一条
            string goodKey = "1111111111111111111111111111111111111111";
            string otherKey = "2222222222222222222222222222222222222222";
            string modrinthJson = "{" +
                "\"" + goodKey + "\": {\"files\": [" +
                "{\"url\": \"https://cdn.example/other.jar\", \"hashes\": {\"sha1\": \"" + otherKey + "\"}}," +
                "{\"url\": \"https://cdn.example/good.jar\", \"hashes\": {\"sha1\": \"" + goodKey + "\"}}" +
                "]}}";
            Dictionary<string, string> modrinth = ModLinkResolve.ParseModrinthResponse(modrinthJson);
            lines.Add($"[8] Modrinth 跳过哈希不符的条目：{modrinth.TryGetValue(goodKey, out string goodUrl) && goodUrl.EndsWith("good.jar")}（{goodUrl}）");
            lines.Add($"[9] Modrinth 不命中时不编造地址：{ModLinkResolve.ParseModrinthResponse("{}").Count == 0}");

            // CurseForge 响应解析：downloadUrl 为空（作者禁分发）与指纹 0 都要跳过
            string cfJson = "{\"data\": {\"exactMatches\": [" +
                "{\"file\": {\"fileFingerprint\": 123456, \"downloadUrl\": \"https://edge.forgecdn.net/files/x.jar\"}}," +
                "{\"file\": {\"fileFingerprint\": 654321, \"downloadUrl\": null}}," +
                "{\"file\": {\"fileFingerprint\": 0, \"downloadUrl\": \"https://edge.forgecdn.net/files/y.jar\"}}" +
                "]}}";
            Dictionary<uint, string> cf = ModLinkResolve.ParseCurseForgeResponse(cfJson);
            lines.Add($"[10] CurseForge 只收可下载的命中：{cf.Count == 1 && cf.ContainsKey(123456)}（{cf.Count} 条）");

            // 没有任何输入时不应该发请求
            bool emptyShortCircuit = ModLinkResolve.QueryCurseForgeAsync(new List<uint>())
                .GetAwaiter().GetResult().Count == 0;
            lines.Add($"[11] 空指纹集合直接返回空：{emptyShortCircuit}");

            // 反查的合并逻辑：Modrinth 命中的不再去 CF 查（避免同一个文件被两边报两遍）
            List<ModLinkSync.Entry> input = new List<ModLinkSync.Entry>
            {
                new ModLinkSync.Entry { Path = "mods/x.jar", Sha1 = goodKey, CfFingerprint = 123456u },
                new ModLinkSync.Entry { Path = "mods/y.jar", Sha1 = null, CfFingerprint = 123456u }
            };
            List<ModLinkResolve.Resolved> merged = ModLinkResolve.ResolveAsync(input).GetAwaiter().GetResult();
            lines.Add($"[12] 免联网也可跑通合并入口：{merged is not null}，返回 {merged.Count} 条（联网情况下才会 >0）");
            lines.Add($"[13] Modrinth 未收录的条目不会被重复登记：{merged.Count(r => string.Equals(r.Path, "mods/x.jar", StringComparison.OrdinalIgnoreCase)) <= 1}");
        }

        private static void Write(List<string> lines)
        {
            string text = string.Join(Environment.NewLine, lines) + Environment.NewLine;
            try
            {
                FileUtils.Write(ModBase.PathTemp + "link-resolve-test.txt", text);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[LinkResolveTest] 报告写入失败");
            }
        }

    }
}
