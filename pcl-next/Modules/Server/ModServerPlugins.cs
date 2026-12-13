using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MeloongCore;
using Newtonsoft.Json.Linq;

namespace PCL
{
    /// <summary>Modrinth 上匹配到的插件版本，比本地版本新才有值。</summary>
    public sealed class PluginUpdateInfo
    {
        public string LatestVersion { get; init; }
        public string ProjectTitle { get; init; }
        public string FileName { get; init; }
        public string DownloadUrl { get; init; }
        public string Sha1 { get; init; }
        public string ProjectUrl { get; init; }
    }

    /// <summary>
    /// 服务器插件目录的辅助操作：删除前备份、Modrinth 更新检查与替换。
    /// 只做文件与网络，不碰 UI；网络失败一律返回 null/抛出由调用方提示。
    /// </summary>
    public static class ModServerPlugins
    {
        public const string BackupFolderName = ".pcl-backup";

        private static readonly Lazy<HttpClient> LazyClient = new(() =>
        {
            var Handler = new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All };
            var Client = new HttpClient(Handler) { Timeout = TimeSpan.FromSeconds(30) };
            Client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent",
                $"PCL-Next/{ModBase.VersionBaseName} (+https://github.com/skchuowei/pcl_next)");
            return Client;
        });

        private static HttpClient Client => LazyClient.Value;

        public static string ComputeSha1(string FilePath)
        {
            using var Stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return Convert.ToHexString(SHA1.HashData(Stream)).ToLowerInvariant();
        }

        /// <summary>把文件复制到 `<插件目录>\.pcl-backup\<时间戳>\`，返回备份路径。</summary>
        public static string Backup(string Folder, string FilePath)
        {
            var BackupFolder = Path.Combine(Folder, BackupFolderName,
                DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
            Directory.CreateDirectory(BackupFolder);
            var Target = Path.Combine(BackupFolder, Path.GetFileName(FilePath));
            File.Copy(FilePath, Target, true);
            return Target;
        }

        /// <summary>
        /// 用 SHA1 反查 Modrinth，再和项目里「同加载器、同 MC 版本」的最新版本比 id。
        /// 返回 null 表示：市场没有这个文件、已是最新、或查询失败（失败时不报「可更新」，避免误导）。
        /// 只查 Modrinth；CurseForge 插件需要 API Key，本轮不接。
        /// </summary>
        public static async Task<PluginUpdateInfo?> CheckModrinthUpdateAsync(string JarPath,
            CancellationToken Token = default)
        {
            var Hash = ComputeSha1(JarPath);
            using var Response = await Client
                .GetAsync("https://api.modrinth.com/v2/version_file/" + Hash + "?algorithm=sha1", Token)
                .ConfigureAwait(false);
            if (!Response.IsSuccessStatusCode)
                return null;

            var Version = JObject.Parse(await Response.Content.ReadAsStringAsync(Token).ConfigureAwait(false));
            var MatchedId = (string)Version["id"];
            var ProjectId = (string)Version["project_id"];
            if (string.IsNullOrWhiteSpace(MatchedId) || string.IsNullOrWhiteSpace(ProjectId))
                return null;

            // 版本号字段（如 v5.5.95-velocity）和插件内 version（5.5.95）格式不同，不能按字符串比；
            // 改为在同一项目的版本列表里找「加载器/MC 版本有交集」的最新一条，与当前文件所属版本比 id。
            var Loaders = (Version["loaders"] as JArray)?.Values<string>().ToList() ?? [];
            var GameVersions = (Version["game_versions"] as JArray)?.Values<string>().ToList() ?? [];

            JObject Latest;
            try
            {
                using var VersionsResponse = await Client
                    .GetAsync("https://api.modrinth.com/v2/project/" + ProjectId + "/version", Token)
                    .ConfigureAwait(false);
                if (!VersionsResponse.IsSuccessStatusCode)
                    return null;
                var All = JArray.Parse(await VersionsResponse.Content.ReadAsStringAsync(Token)
                    .ConfigureAwait(false));
                Latest = All.OfType<JObject>()
                    .Where(item => Intersects(item["loaders"] as JArray, Loaders))
                    .Where(item => Intersects(item["game_versions"] as JArray, GameVersions))
                    .OrderByDescending(item => (DateTime?)item["date_published"] ?? DateTime.MinValue)
                    .FirstOrDefault();
                if (Latest is null)
                    return null;
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "读取 Modrinth 版本列表失败：" + ProjectId);
                return null;
            }

            if (string.Equals((string)Latest["id"], MatchedId, StringComparison.OrdinalIgnoreCase))
                return null;

            var Files = Latest["files"] as JArray;
            var File = Files?.OfType<JObject>().FirstOrDefault(item => item["primary"]?.Value<bool>() == true)
                       ?? Files?.OfType<JObject>().FirstOrDefault();
            var Url = (string)File?["url"];
            if (string.IsNullOrWhiteSpace(Url))
                return null;

            string Title = null;
            string Slug = null;
            try
            {
                using var ProjectResponse = await Client
                    .GetAsync("https://api.modrinth.com/v2/project/" + ProjectId, Token)
                    .ConfigureAwait(false);
                if (ProjectResponse.IsSuccessStatusCode)
                {
                    var Project = JObject.Parse(await ProjectResponse.Content.ReadAsStringAsync(Token)
                        .ConfigureAwait(false));
                    Title = (string)Project["title"];
                    Slug = (string)Project["slug"];
                }
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "读取 Modrinth 项目信息失败：" + ProjectId);
            }

            return new PluginUpdateInfo
            {
                LatestVersion = (string)Latest["version_number"] ?? "新版本",
                ProjectTitle = string.IsNullOrWhiteSpace(Title) ? Path.GetFileNameWithoutExtension(JarPath) : Title,
                FileName = (string)File?["filename"] ?? Path.GetFileName(JarPath),
                DownloadUrl = Url,
                Sha1 = (string)File?["hashes"]?["sha1"],
                ProjectUrl = !string.IsNullOrWhiteSpace(Slug)
                    ? "https://modrinth.com/plugin/" + Slug
                    : "https://modrinth.com/project/" + ProjectId
            };
        }

        private static bool Intersects(JArray Left, List<string> Right)
        {
            if (Left is null || Right.Count == 0)
                return true;
            return Left.Values<string>().Any(Value =>
                Right.Contains(Value, StringComparer.OrdinalIgnoreCase));
        }

        /// <summary>
        /// 下载新版并替换旧 jar：旧文件先备份，原先停用的插件保持停用（新文件加 .disabled）。
        /// 下载或校验失败不会改动旧文件。
        /// </summary>
        public static async Task<string> ApplyUpdateAsync(string Folder, string JarPath, PluginUpdateInfo Update,
            CancellationToken Token = default)
        {
            var Disabled = JarPath.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase);
            var TempPath = Path.Combine(Folder, ".pcl-update-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var Response = await Client
                           .GetAsync(Update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, Token)
                           .ConfigureAwait(false))
                {
                    Response.EnsureSuccessStatusCode();
                    await using var Source = await Response.Content.ReadAsStreamAsync(Token).ConfigureAwait(false);
                    await using var Target = new FileStream(TempPath, FileMode.Create, FileAccess.Write,
                        FileShare.None, 81920, true);
                    await Source.CopyToAsync(Target, Token).ConfigureAwait(false);
                }

                if (!string.IsNullOrWhiteSpace(Update.Sha1))
                {
                    var Actual = ComputeSha1(TempPath);
                    if (!string.Equals(Actual, Update.Sha1, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("下载文件校验失败（SHA1 不一致）");
                }

                Backup(Folder, JarPath);

                var TargetName = string.IsNullOrWhiteSpace(Update.FileName)
                    ? Path.GetFileName(JarPath)
                    : Update.FileName;
                if (Disabled && !TargetName.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase))
                    TargetName += ".disabled";
                var TargetPath = Path.Combine(Folder, TargetName);

                File.Move(TempPath, TargetPath, true);
                if (!string.Equals(Path.GetFullPath(TargetPath), Path.GetFullPath(JarPath),
                        StringComparison.OrdinalIgnoreCase))
                    File.Delete(JarPath);
                return TargetPath;
            }
            finally
            {
                try
                {
                    if (File.Exists(TempPath))
                        File.Delete(TempPath);
                }
                catch
                {
                    // 临时文件清理失败不影响结果
                }
            }
        }

        /// <summary>已装插件的名称集合（用于依赖判断），大小写不敏感。</summary>
        public static bool IsSatisfied(string Dependency, System.Collections.Generic.IEnumerable<string> InstalledNames)
        {
            foreach (var Name in InstalledNames)
            {
                if (string.Equals(Name, Dependency, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
    }
}