using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MeloongCore;

namespace PCL
{

    /// <summary>
    /// 联机资源传输（阶段 3）。
    /// <para>
    /// 房主起一个**只读**的最小 HTTP 服务，只对外提供清单里列出的那些文件；加入者按「内网直连 → IPv6 → overlay」
    /// 的顺序探测并下载，带 Range 续传与 SHA256 校验。
    /// </para>
    /// <para>
    /// 不用 <see cref="HttpListener"/> 的原因：绑定非回环地址要预先注册 URL ACL（netsh http add urlacl），
    /// 普通权限下直接 AccessDenied，用户还得手动提权。这里用 TcpListener 自己实现 GET/HEAD + Range，
    /// 只做这一件事，反而更可控 —— 也更容易把「只读、只给白名单文件、拒绝穿越」写死。
    /// </para>
    /// </summary>
    public static class ModLinkTransfer
    {

        /// <summary>传输服务的默认端口，与清单里发布的端口一致。</summary>
        public const int DefaultPort = ModLinkSync.DefaultTransferPort;

        #region 房主侧服务

        /// <summary>
        /// 只读文件服务。构造时给一份「相对路径 → 绝对路径」的白名单，之后任何不在白名单里的请求一律 404，
        /// 不做目录枚举、不接受 PUT/DELETE、不接受绝对路径与 `..`。
        /// </summary>
        public sealed class Server : IDisposable
        {
            private readonly Dictionary<string, string> _allowed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            private readonly object _lock = new object();
            private TcpListener _listener;
            private CancellationTokenSource _cts;
            private Task _acceptLoop;
            private int _port;
            private bool _disposed;

            /// <param name="port">监听端口；传 0 表示由系统分配（自检用），启动后用 <see cref="Port"/> 取实际端口。</param>
            /// <param name="files">允许对外提供的文件：<c>(相对路径, 绝对路径)</c>。相对路径用正斜杠。</param>
            public Server(int port, IEnumerable<(string RelativePath, string FullPath)> files)
            {
                if (files is null)
                    throw new ArgumentNullException(nameof(files));
                foreach ((string relative, string full) in files)
                {
                    if (string.IsNullOrWhiteSpace(relative) || string.IsNullOrWhiteSpace(full))
                        continue;
                    string key = relative.Trim().Replace('\\', '/').TrimStart('/');
                    // 白名单本身就带 .. 的话，等于自己开后门，直接拒绝而不是「尽力修正」
                    if (key.Contains(".."))
                        throw new ArgumentException("白名单里出现越界路径：" + relative);
                    _allowed[key] = full;
                }
                _port = port;
            }

            /// <summary>实际监听端口（传 0 构造时，启动后才有意义）。</summary>
            public int Port => _port;

            /// <summary>对外提供的文件数。</summary>
            public int FileCount => _allowed.Count;

            public void Start()
            {
                if (_disposed)
                    throw new ObjectDisposedException(nameof(Server));
                if (_listener is not null)
                    return;
                _listener = new TcpListener(IPAddress.Any, _port);
                _listener.Start();
                _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _cts = new CancellationTokenSource();
                _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
                Logger.Info($"[LinkTransfer] 只读文件服务已启动：0.0.0.0:{_port}，可提供 {_allowed.Count} 个文件");
            }

            private async Task AcceptLoopAsync(CancellationToken ct)
            {
                while (!ct.IsCancellationRequested)
                {
                    TcpClient client;
                    try
                    {
                        client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "[LinkTransfer] 接受连接失败");
                        continue;
                    }
                    _ = Task.Run(() => HandleClientAsync(client), CancellationToken.None);
                }
            }

            private async Task HandleClientAsync(TcpClient client)
            {
                using (client)
                {
                    client.NoDelay = true;
                    try
                    {
                        using NetworkStream stream = client.GetStream();
                        string requestLine = await ReadLineAsync(stream).ConfigureAwait(false);
                        if (string.IsNullOrEmpty(requestLine))
                            return;
                        string[] parts = requestLine.Split(' ');
                        if (parts.Length < 2)
                            return;
                        string method = parts[0].ToUpperInvariant();
                        string rawPath = parts[1];
                        Dictionary<string, string> headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        while (true)
                        {
                            string line = await ReadLineAsync(stream).ConfigureAwait(false);
                            if (string.IsNullOrEmpty(line))
                                break;
                            int colon = line.IndexOf(':');
                            if (colon > 0)
                                headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
                        }
                        if (method != "GET" && method != "HEAD")
                        {
                            await WriteStatusAsync(stream, "405 Method Not Allowed", "只支持 GET / HEAD").ConfigureAwait(false);
                            return;
                        }
                        string relative;
                        try
                        {
                            relative = Uri.UnescapeDataString(rawPath).TrimStart('/');
                        }
                        catch (UriFormatException)
                        {
                            await WriteStatusAsync(stream, "400 Bad Request", "路径编码非法").ConfigureAwait(false);
                            return;
                        }
                        if (relative.Contains("..") || Path.IsPathRooted(relative))
                        {
                            await WriteStatusAsync(stream, "403 Forbidden", "拒绝越界路径").ConfigureAwait(false);
                            return;
                        }
                        string full;
                        FileInfo info;
                        lock (_lock)
                        {
                            if (!_allowed.TryGetValue(relative, out full))
                            {
                                _ = WriteStatusAsync(stream, "404 Not Found", "不在清单里的文件").ConfigureAwait(false);
                                return;
                            }
                            info = new FileInfo(full);
                        }
                        if (!info.Exists)
                        {
                            await WriteStatusAsync(stream, "404 Not Found", "文件已不存在").ConfigureAwait(false);
                            return;
                        }
                        long total = info.Length;
                        long start = 0;
                        long end = total - 1;
                        bool partial = false;
                        if (headers.TryGetValue("Range", out string rangeHeader) && TryParseRange(rangeHeader, total, out start, out end))
                            partial = true;
                        if (total == 0)
                        {
                            start = 0;
                            end = -1;
                        }
                        if (start > end && total > 0)
                        {
                            await WriteStatusAsync(stream, "416 Range Not Satisfiable", "Range 超出文件长度").ConfigureAwait(false);
                            return;
                        }
                        long length = total == 0 ? 0 : end - start + 1;
                        StringBuilder head = new StringBuilder();
                        head.Append(partial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                        head.Append("Content-Type: application/octet-stream\r\n");
                        head.Append("Accept-Ranges: bytes\r\n");
                        head.Append("Content-Length: ").Append(length).Append("\r\n");
                        if (partial)
                            head.Append("Content-Range: bytes ").Append(start).Append('-').Append(end).Append('/').Append(total).Append("\r\n");
                        head.Append("Connection: close\r\n\r\n");
                        byte[] headBytes = Encoding.ASCII.GetBytes(head.ToString());
                        await stream.WriteAsync(headBytes).ConfigureAwait(false);
                        if (method == "HEAD" || length == 0)
                            return;
                        using FileStream fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read);
                        fs.Seek(start, SeekOrigin.Begin);
                        byte[] buffer = new byte[64 * 1024];
                        long remaining = length;
                        while (remaining > 0)
                        {
                            int want = (int)Math.Min(buffer.Length, remaining);
                            int read = await fs.ReadAsync(buffer.AsMemory(0, want)).ConfigureAwait(false);
                            if (read <= 0)
                                break;
                            await stream.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                            remaining -= read;
                        }
                    }
                    catch (IOException)
                    {
                        // 对方提前断开是常态（探测、取消），不记日志
                    }
                    catch (Exception ex)
                    {
                        Logger.Warn(ex, "[LinkTransfer] 处理连接失败");
                    }
                }
            }

            private static async Task WriteStatusAsync(NetworkStream stream, string status, string message)
            {
                byte[] body = Encoding.UTF8.GetBytes(message);
                StringBuilder head = new StringBuilder();
                head.Append("HTTP/1.1 ").Append(status).Append("\r\n");
                head.Append("Content-Type: text/plain; charset=utf-8\r\n");
                head.Append("Content-Length: ").Append(body.Length).Append("\r\n");
                head.Append("Connection: close\r\n\r\n");
                await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString())).ConfigureAwait(false);
                await stream.WriteAsync(body).ConfigureAwait(false);
            }

            private static async Task<string> ReadLineAsync(NetworkStream stream)
            {
                StringBuilder sb = new StringBuilder();
                byte[] buffer = new byte[1];
                while (true)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(0, 1)).ConfigureAwait(false);
                    if (read <= 0)
                        return sb.Length > 0 ? sb.ToString() : null;
                    char c = (char)buffer[0];
                    if (c == '\n')
                        return sb.ToString().TrimEnd('\r');
                    sb.Append(c);
                    if (sb.Length > 8192)
                        return sb.ToString();
                }
            }

            private static bool TryParseRange(string header, long total, out long start, out long end)
            {
                start = 0;
                end = total - 1;
                if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
                    return false;
                string spec = header.Substring(6).Trim();
                int dash = spec.IndexOf('-');
                if (dash < 0)
                    return false;
                string startText = spec.Substring(0, dash).Trim();
                string endText = spec.Substring(dash + 1).Trim();
                if (startText.Length == 0)
                {
                    // 形如 "-100"：末尾若干字节，联机同步用不上，直接当作整文件
                    return false;
                }
                if (!long.TryParse(startText, out start) || start < 0 || start >= total)
                    return false;
                if (endText.Length == 0)
                {
                    end = total - 1;
                    return true;
                }
                if (!long.TryParse(endText, out end) || end < start)
                    return false;
                end = Math.Min(end, total - 1);
                return true;
            }

            public void Dispose()
            {
                if (_disposed)
                    return;
                _disposed = true;
                try
                {
                    _cts?.Cancel();
                }
                catch (Exception)
                {
                    // 忽略
                }
                try
                {
                    _listener?.Stop();
                }
                catch (Exception)
                {
                    // 忽略
                }
                _listener = null;
                _cts?.Dispose();
                _cts = null;
                Logger.Info("[LinkTransfer] 只读文件服务已停止");
            }
        }

        #endregion

        #region 加入者侧

        private static readonly HttpClient Client = CreateClient();

        private static HttpClient CreateClient()
        {
            HttpClient client = new HttpClient();
            // 大文件传输不能挂请求级超时；取消由 CancellationToken 负责
            client.Timeout = Timeout.InfiniteTimeSpan;
            return client;
        }

        private static string BuildUrl(string endpoint, string relativePath)
        {
            string path = relativePath.Replace('\\', '/').TrimStart('/');
            return $"http://{endpoint}/{Uri.EscapeDataString(path).Replace("%2F", "/")}";
        }

        /// <summary>
        /// 并发探测一组端点，返回第一个能建立 TCP 连接的（内网地址应排在前面）。
        /// 探测只建立连接、立即关闭，不下载任何内容。
        /// </summary>
        public static async Task<string> PickEndpointAsync(IEnumerable<string> endpoints, int timeoutMs = 1500)
        {
            List<string> candidates = new List<string>();
            foreach (string endpoint in endpoints ?? Array.Empty<string>())
            {
                if (!string.IsNullOrWhiteSpace(endpoint))
                    candidates.Add(endpoint.Trim());
            }
            if (candidates.Count == 0)
                return null;
            List<Task<(string Endpoint, bool Ok)>> probes = new List<Task<(string, bool)>>();
            foreach (string endpoint in candidates)
                probes.Add(ProbeAsync(endpoint, timeoutMs));
            while (probes.Count > 0)
            {
                Task<(string Endpoint, bool Ok)> done = await Task.WhenAny(probes).ConfigureAwait(false);
                probes.Remove(done);
                (string endpoint, bool ok) = await done.ConfigureAwait(false);
                if (ok)
                    return endpoint;
            }
            return null;
        }

        private static async Task<(string Endpoint, bool Ok)> ProbeAsync(string endpoint, int timeoutMs)
        {
            using CancellationTokenSource cts = new CancellationTokenSource(timeoutMs);
            try
            {
                string host = endpoint;
                int port = DefaultPort;
                IPEndPoint parsed;
                if (IPEndPoint.TryParse(endpoint, out parsed))
                {
                    host = parsed.Address.ToString();
                    port = parsed.Port;
                }
                using TcpClient probe = new TcpClient();
                await probe.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
                return (endpoint, true);
            }
            catch (Exception)
            {
                return (endpoint, false);
            }
        }

        /// <summary>
        /// 从房主的只读服务下载一个文件，支持断点续传（`.part`）与 SHA256 校验。
        /// 校验失败会删掉 `.part`，避免下次续传接在一段坏数据后面。
        /// </summary>
        public static Task DownloadFileAsync(string endpoint, string relativePath, string destinationPath,
            string expectedSha256, IProgress<double> progress = null, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(endpoint))
                throw new ArgumentException("缺少传输端点");
            if (string.IsNullOrWhiteSpace(relativePath))
                throw new ArgumentException("缺少相对路径");
            return DownloadUrlAsync(BuildUrl(endpoint, relativePath), destinationPath, expectedSha256, progress, ct);
        }

        /// <summary>
        /// 从任意 URL 下载并校验，逻辑与房主传输共用：`.part` 续传、SHA256 校验、失败删残留。
        /// 官方渠道（Modrinth / CurseForge CDN）走的是同一个入口，这样「少传」与「传」不会有两套质量口径。
        /// </summary>
        public static async Task DownloadUrlAsync(string url, string destinationPath,
            string expectedSha256, IProgress<double> progress = null, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(url))
                throw new ArgumentException("缺少下载地址");
            if (string.IsNullOrWhiteSpace(destinationPath))
                throw new ArgumentException("缺少目标路径");
            string partPath = destinationPath + ".part";
            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath) ?? ".");
            long existing = File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
            using HttpRequestMessage request = new HttpRequestMessage(HttpMethod.Get, url);
            if (existing > 0)
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(existing, null);
            using HttpResponseMessage response = await Client
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.PartialContent)
            {
                // 续传：追加到已有 .part
            }
            else if (response.IsSuccessStatusCode)
            {
                // 服务器没按 Range 返回（或本来就是从头下），只能重来
                existing = 0;
            }
            else
            {
                throw new HttpRequestException($"下载失败：{response.StatusCode}（{url}）");
            }
            long total = existing + (response.Content.Headers.ContentLength ?? 0);
            long received = existing;
            FileMode mode = existing > 0 ? FileMode.Append : FileMode.Create;
            using (FileStream fs = new FileStream(partPath, mode, FileAccess.Write, FileShare.None))
            using (Stream body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            {
                byte[] buffer = new byte[64 * 1024];
                while (true)
                {
                    int read = await body.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                    if (read <= 0)
                        break;
                    await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    if (total > 0)
                        progress?.Report((double)received / total);
                }
            }
            string actual;
            using (FileStream verify = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                actual = Convert.ToHexString(SHA256.HashData(verify)).ToLowerInvariant();
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    File.Delete(partPath);
                }
                catch (Exception)
                {
                    // 删不掉就留着，下次会重新校验
                }
                throw new InvalidDataException(
                    $"文件校验失败：{url}（期望 {expectedSha256}，实际 {actual}），已删除未完成的下载");
            }
            if (File.Exists(destinationPath))
                File.Delete(destinationPath);
            File.Move(partPath, destinationPath);
            progress?.Report(1.0);
        }

        #endregion

    }
}
