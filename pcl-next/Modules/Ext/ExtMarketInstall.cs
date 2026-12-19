using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using MeloongCore;

namespace PCL
{
    /// <summary>
    /// 市场安装：下载 Release 附件 → 校验 sha256 → 交给 <see cref="ExtStore"/> 安装。
    ///
    /// 与本地装包的区别只有一步「下载」：校验值来自索引（Actions 从 Release asset 的 digest 取），
    /// 因此即使包地址被中间人替换，哈希对不上也不会落到 ExtStore。
    /// 下载走 <see cref="ModGitHub.GetBytes"/>，与索引读取共用同一套镜像候选与限流判定。
    /// </summary>
    internal static class ExtMarketInstall
    {
        /// <summary>下载暂存目录。以「.」开头，不会出现在扩展扫描结果里。</summary>
        public static string CacheDir => ExtStore.RootDir + @".cache\market\";

        /// <summary>
        /// 安装一条市场条目，返回安装后的扩展 id。失败抛用户可读中文异常。
        /// <paramref name="onStage"/> 用于把「下载中 / 安装中」回显到界面。
        /// </summary>
        public static string Install(ExtMarketEntry entry, Action<string> onStage = null)
        {
            if (entry is null)
                throw new Exception("扩展条目为空");
            if (entry.IsOfficialBundle)
                throw new Exception("官方补丁扩展由 Next 自动选择版本，请使用 InstallOfficialBundle");
            if (!entry.IsValid)
                throw new Exception("该条目未通过校验：" + entry.Error);
            if (!entry.Installable)
                throw new Exception(string.IsNullOrEmpty(entry.Note)
                    ? "该条目没有可用的扩展包地址，暂时无法安装（请等索引刷新后再试）"
                    : entry.Note);
            if (string.IsNullOrEmpty(entry.PackageUrl))
                throw new Exception("该条目没有扩展包下载地址");
            if (entry.Sha256.Length != 64)
                throw new Exception("该条目没有有效的 sha256，已拒绝安装");

            onStage?.Invoke("正在下载扩展包…");
            Logger.Info($"[ExtMarket] 开始下载 {entry.Id} {entry.Version}：{entry.PackageUrl}");
            byte[] package = DownloadPackage(entry);

            string actual = Sha256Of(package);
            if (!actual.Equals(entry.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new Exception(
                    $"扩展包校验失败：索引记录 {entry.Sha256}，实际下载 {actual}。" +
                    "文件可能被替换或索引已过期，已拒绝安装。");

            onStage?.Invoke("校验通过，正在安装…");
            DirectoryUtils.Create(CacheDir);
            // 文件名只用白名单字符，避免 id 里的字符把路径带出缓存目录
            string safeName = $"{Sanitize(entry.Id)}-{Sanitize(entry.Version)}-{Guid.NewGuid().ToString("N").Substring(0, 8)}.pclnx";
            string tempPath = CacheDir + safeName;
            try
            {
                File.WriteAllBytes(tempPath, package);
                string installed = ExtStore.Install(tempPath);
                Logger.Info($"[ExtMarket] 已安装 {installed}（来源：市场，{package.Length} 字节）");
                return installed;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch (Exception ex)
                {
                    Logger.Info($"[ExtMarket] 清理下载暂存失败（不影响安装）：{tempPath}｜{ex.Message}");
                }
            }
        }

        /// <summary>
        /// 安装扩展市场里的单一「官方补丁扩展」条目：不下发固定包，而是交给 OfficialHotfixManager
        /// 按当前 Next 的 VersionCode 重新读取官方索引，自动选择并安装 / 更新所有适用修复包。
        /// </summary>
        public static List<string> InstallOfficialBundle(ExtMarketEntry entry, Action<string> onStage = null)
        {
            if (entry is null || !entry.IsOfficialBundle)
                throw new Exception("该条目不是官方补丁扩展");
            if (!entry.IsValid)
                throw new Exception("官方补丁扩展条目未通过校验：" + entry.Error);
            if (!entry.Installable)
                throw new Exception(string.IsNullOrEmpty(entry.Note)
                    ? "当前版本暂时无法安装官方补丁扩展"
                    : entry.Note);

            var installedIds = OfficialHotfixManager.InstallForCurrentNext(stage => onStage?.Invoke(stage));
            Logger.Info($"[ExtMarket] 官方补丁扩展安装完成（Next 自动选择）：{string.Join("、", installedIds)}");
            return installedIds;
        }

        /// <summary>官方本地调试索引解析出的包路径允许直接读取，其它条目一律走 GitHub 请求层。</summary>
        private static byte[] DownloadPackage(ExtMarketEntry entry)
        {
            bool isHttp = Uri.TryCreate(entry.PackageUrl, UriKind.Absolute, out var uri) &&
                          (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
            if (isHttp)
                return ModGitHub.GetBytes(entry.PackageUrl);
            if (entry.IsOfficial && Path.IsPathRooted(entry.PackageUrl))
            {
                if (!File.Exists(entry.PackageUrl))
                    throw new Exception("官方补丁包文件不存在：" + entry.PackageUrl);
                return File.ReadAllBytes(entry.PackageUrl);
            }
            throw new Exception("扩展包地址无效：" + entry.PackageUrl);
        }

        public static string Sha256Of(byte[] data)
        {
            using var sha = SHA256.Create();
            return ToHex(sha.ComputeHash(data));
        }

        private static string ToHex(byte[] bytes)
        {
            var builder = new StringBuilder(bytes.Length * 2);
            foreach (byte value in bytes)
                builder.Append(value.ToString("x2"));
            return builder.ToString();
        }

        private static string Sanitize(string text)
        {
            var builder = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                bool ok = c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' || c == '.' || c == '-' || c == '_';
                builder.Append(ok ? c : '_');
            }
            return builder.Length == 0 ? "ext" : builder.ToString();
        }
    }
}
