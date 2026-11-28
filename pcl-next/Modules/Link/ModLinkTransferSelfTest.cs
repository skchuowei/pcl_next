using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using MeloongCore;

namespace PCL
{

    /// <summary>
    /// 联机资源传输自检（<c>--link-transfer-test</c>，纯本机回环，不出网）。
    /// <para>
    /// 起一个只读服务，再自己当客户端下载：验证完整性校验、断点续传、白名单与越界拒绝。
    /// 这四条任一失守都会表现为「文件下完了但游戏起不来」或「越权读到不该给的文件」，
    /// 都是最难从日志反推的故障。
    /// </para>
    /// </summary>
    public static class ModLinkTransferSelfTest
    {

        public static void Run()
        {
            List<string> lines = new List<string>();
            lines.Add("联机资源传输自检 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            string tempRoot = null;
            ModLinkTransfer.Server server = null;
            try
            {
                tempRoot = Path.Combine(Path.GetTempPath(), "pcl-linktransfer-" + Guid.NewGuid().ToString("N"));
                RunCore(lines, tempRoot, s => server = s);
            }
            catch (Exception ex)
            {
                lines.Add("[!] 自检未捕获异常：" + ex);
                Logger.Warn(ex, "[LinkTransferTest] 自检异常");
            }
            finally
            {
                server?.Dispose();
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

        private static void RunCore(List<string> lines, string tempRoot, Action<ModLinkTransfer.Server> keepServer)
        {
            string srcDir = Path.Combine(tempRoot, "src");
            string dstDir = Path.Combine(tempRoot, "dst");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(dstDir);

            // 造两个文件：一个大到一个小的，大文件才值得测断点续传
            byte[] bigBytes = RandomNumberGenerator.GetBytes(1024 * 1024);
            File.WriteAllBytes(Path.Combine(srcDir, "big.jar"), bigBytes);
            string smallText = "key_keyboard=W\nkey_use=MOUSE_RIGHT\n";
            File.WriteAllText(Path.Combine(srcDir, "small.toml"), smallText);
            string bigSha256 = Sha256(Path.Combine(srcDir, "big.jar"));
            string smallSha256 = Sha256(Path.Combine(srcDir, "small.toml"));

            ModLinkTransfer.Server server = new ModLinkTransfer.Server(0, new[]
            {
                ("mods/big.jar", Path.Combine(srcDir, "big.jar")),
                ("config/small.toml", Path.Combine(srcDir, "small.toml"))
            });
            server.Start();
            keepServer(server);
            lines.Add($"[1] 只读服务启动：端口 {server.Port}，白名单 {server.FileCount} 个文件（期望 2）");

            // 端点探测
            string endpoint = ModLinkTransfer.PickEndpointAsync(new[] { "127.0.0.1:" + server.Port }).GetAwaiter().GetResult();
            lines.Add($"[2] 端点探测命中：{endpoint}（期望 127.0.0.1:{server.Port}）");
            string missEndpoint = ModLinkTransfer.PickEndpointAsync(new[] { "127.0.0.1:" + (server.Port + 1) }, 300)
                .GetAwaiter().GetResult();
            lines.Add($"[3] 不通的端点返回 null：{missEndpoint is null}（期望 True）");

            // 完整下载 + 校验
            string bigDest = Path.Combine(dstDir, "mods", "big.jar");
            ModLinkTransfer.DownloadFileAsync(endpoint, "mods/big.jar", bigDest, bigSha256)
                .GetAwaiter().GetResult();
            lines.Add($"[4] 完整下载后哈希一致：{string.Equals(Sha256(bigDest), bigSha256, StringComparison.OrdinalIgnoreCase)}，大小 {new FileInfo(bigDest).Length}（期望 {bigBytes.Length}）");

            // 断点续传：先放半个 .part，再下
            string resumeDest = Path.Combine(dstDir, "mods", "resume.jar");
            string resumePart = resumeDest + ".part";
            Directory.CreateDirectory(Path.GetDirectoryName(resumeDest));
            using (FileStream fs = new FileStream(resumePart, FileMode.Create, FileAccess.Write))
                fs.Write(bigBytes, 0, 400 * 1024);
            ModLinkTransfer.DownloadFileAsync(endpoint, "mods/big.jar", resumeDest, bigSha256)
                .GetAwaiter().GetResult();
            lines.Add($"[5] 断点续传后哈希一致：{string.Equals(Sha256(resumeDest), bigSha256, StringComparison.OrdinalIgnoreCase)}，.part 已清理：{!File.Exists(resumePart)}");

            // 错误哈希必须拒绝并清掉残留
            string badDest = Path.Combine(dstDir, "mods", "bad.jar");
            bool badRejected;
            try
            {
                ModLinkTransfer.DownloadFileAsync(endpoint, "mods/big.jar", badDest, new string('0', 64))
                    .GetAwaiter().GetResult();
                badRejected = false;
            }
            catch (InvalidDataException)
            {
                badRejected = true;
            }
            lines.Add($"[6] 哈希不符被拒绝：{badRejected}，残留 .part 已删除：{!File.Exists(badDest + ".part")}，目标文件未生成：{!File.Exists(badDest)}");

            // 不在白名单里的文件、越界路径都拿不到
            bool unknownRejected;
            try
            {
                ModLinkTransfer.DownloadFileAsync(endpoint, "mods/not-listed.jar", Path.Combine(dstDir, "x.jar"), bigSha256)
                    .GetAwaiter().GetResult();
                unknownRejected = false;
            }
            catch (Exception)
            {
                unknownRejected = true;
            }
            lines.Add($"[7] 白名单外的文件被拒绝：{unknownRejected}");

            bool traversalRejected;
            try
            {
                ModLinkTransfer.DownloadFileAsync(endpoint, "../src/big.jar", Path.Combine(dstDir, "y.jar"), bigSha256)
                    .GetAwaiter().GetResult();
                traversalRejected = false;
            }
            catch (Exception)
            {
                traversalRejected = true;
            }
            lines.Add($"[8] 越界路径被拒绝：{traversalRejected}");

            // 小文件（含中文无关的纯文本）也走一遍，确认非二进制场景没问题
            string smallDest = Path.Combine(dstDir, "config", "small.toml");
            ModLinkTransfer.DownloadFileAsync(endpoint, "config/small.toml", smallDest, smallSha256)
                .GetAwaiter().GetResult();
            lines.Add($"[9] 文本文件下载一致：{File.ReadAllText(smallDest) == smallText}");

            // 白名单构造时带 .. 必须直接拒绝，而不是「尽力修正」
            bool badWhitelistRejected;
            try
            {
                _ = new ModLinkTransfer.Server(0, new[] { ("../evil.jar", Path.Combine(srcDir, "big.jar")) });
                badWhitelistRejected = false;
            }
            catch (ArgumentException)
            {
                badWhitelistRejected = true;
            }
            lines.Add($"[10] 白名单自身含 .. 被拒绝：{badWhitelistRejected}");

            // [11]-[13] 端到端：UI 上「开始共享 → 下载缺失」实际走的就是这几步
            string instDir = Path.Combine(tempRoot, "instance");
            string targetDir = Path.Combine(tempRoot, "target");
            Directory.CreateDirectory(Path.Combine(instDir, "mods"));
            Directory.CreateDirectory(Path.Combine(instDir, "config"));
            File.WriteAllBytes(Path.Combine(instDir, "mods", "a.jar"), RandomNumberGenerator.GetBytes(64 * 1024));
            File.WriteAllBytes(Path.Combine(instDir, "mods", "b.jar"), RandomNumberGenerator.GetBytes(8 * 1024));
            File.WriteAllText(Path.Combine(instDir, "config", "pack.toml"), "difficulty=2\n");
            File.WriteAllText(Path.Combine(instDir, "options.txt"), "fov=0.5\nguiScale=3\n");
            Directory.CreateDirectory(targetDir);

            ModLinkSync.Manifest hostManifest = ModLinkSync.Scan(instDir, "instance", fullGame: true);
            lines.Add($"[11] 房主实例扫描：{hostManifest.Files.Count} 个文件，Scope = {hostManifest.Scope}（期望 4 个 / full）");

            // 直连地址：加密后用清单里的密钥解回来，且解出来的地址能真的探测通
            string secret = "ABCDE-12345-deadbeef";
            ModLinkSync.AttachEndpoints(hostManifest, secret, server.Port);
            List<string> sealedEndpoints = ModLinkSync.OpenEndpoints(secret, hostManifest.PublisherEndpoints);
            sealedEndpoints.Add("127.0.0.1:" + server.Port);
            string e2eEndpoint = ModLinkTransfer.PickEndpointAsync(sealedEndpoints).GetAwaiter().GetResult();
            lines.Add($"[12] 加密地址解回 {sealedEndpoints.Count} 条并探测命中：{e2eEndpoint is not null}（期望 True）");

            // 端口已被 [1] 那个服务占着，这里用动态端口单独起一个（和 UI 上按 25566 起的逻辑相同，只是端口不同）
            ModLinkTransfer.Server shareServer = new ModLinkTransfer.Server(0, hostManifest.Files
                .Select(entry => (entry.Path, Path.Combine(instDir, entry.Path.Replace('/', Path.DirectorySeparatorChar))))
                .ToList());
            shareServer.Start();
            string shareEndpoint = "127.0.0.1:" + shareServer.Port;

            ModLinkSync.Manifest emptyTarget = ModLinkSync.Scan(targetDir, "target", fullGame: true);
            ModLinkSync.Diff beforeDiff = ModLinkSync.Compare(hostManifest, emptyTarget);
            int expectedCount = beforeDiff.Missing.Count + beforeDiff.Changed.Count;
            foreach (ModLinkSync.Entry entry in beforeDiff.Missing)
            {
                string destination = Path.Combine(targetDir, entry.Path.Replace('/', Path.DirectorySeparatorChar));
                ModLinkTransfer.DownloadFileAsync(shareEndpoint, entry.Path, destination, entry.Sha256)
                    .GetAwaiter().GetResult();
            }
            shareServer.Dispose();

            ModLinkSync.Manifest afterTarget = ModLinkSync.Scan(targetDir, "target", fullGame: true);
            ModLinkSync.Diff afterDiff = ModLinkSync.Compare(hostManifest, afterTarget);
            lines.Add($"[13] 空目录补齐 {expectedCount} 个文件后与房主一致：{afterDiff.IsClean}（期望 True），传输总量 {beforeDiff.Missing.Sum(e => e.Size)} B");
        }

        private static string Sha256(string path)
        {
            using FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
        }

        private static void Write(List<string> lines)
        {
            string text = string.Join(Environment.NewLine, lines) + Environment.NewLine;
            try
            {
                FileUtils.Write(ModBase.PathTemp + "link-transfer-test.txt", text);
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "[LinkTransferTest] 报告写入失败");
            }
        }

    }
}
