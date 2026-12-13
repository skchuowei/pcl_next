using System.Diagnostics;
using System.Net.Http;
using System.Text;

namespace PCL.Download.Servers;

/// <summary>
/// Forge / NeoForge 服务端安装：执行安装器的 <c>--installServer</c>，并探测安装产物。
/// <para>
/// 1.17 起安装器不再产出单一 server jar，而是生成 <c>libraries\</c> + <c>run.bat</c> /
/// <c>run.sh</c> + <c>user_jvm_args.txt</c>；1.16.5 及更老仍生成 <c>forge-&lt;ver&gt;.jar</c>。
/// 因此安装结束后必须按磁盘实际产物决定启动入口，不能写死 jar 名。
/// </para>
/// </summary>
public static class ForgelikeServerInstaller
{
    private const int TailLines = 30;

    /// <summary>
    /// 在服务端目录内执行安装器。失败时抛 <see cref="ServerCoreException"/>，并把安装器输出尾部带在消息里。
    /// </summary>
    public static ServerInstallResult Install(string javaExe, string serverDirectory, ServerInstallerSpec spec,
        Action<string>? onOutput = null, Action<int, int, string>? onPrefetchProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(javaExe);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverDirectory);
        ArgumentNullException.ThrowIfNull(spec);

        var installerPath = Path.Combine(serverDirectory, spec.InstallerFileName);
        if (!File.Exists(installerPath))
            throw new ServerCoreException($"安装器不存在：{spec.InstallerFileName}");

        if (Path.IsPathRooted(javaExe) && !File.Exists(javaExe))
            throw new ServerCoreException($"找不到 Java：{javaExe}");

        // 先把安装器依赖的库拉到 libraries\，安装器发现文件已存在就会跳过下载。
        PrefetchLibraries(serverDirectory, installerPath, spec, onPrefetchProgress, cancellationToken);

        var tail = new Queue<string>();
        var tailLock = new object();
        void OnLine(string? line)
        {
            if (line is null) return;
            onOutput?.Invoke(line);
            lock (tailLock)
            {
                tail.Enqueue(line);
                while (tail.Count > TailLines) tail.Dequeue();
            }
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = javaExe,
            WorkingDirectory = serverDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-jar");
        startInfo.ArgumentList.Add(spec.InstallerFileName);

        // 执行一次安装器；extraArgs 追加在 --installServer 之后（例如 --mirror）。
        // 返回值：(退出码, 输出尾部)。超时抛 ServerCoreException。
        (int ExitCode, string Tail) RunOnce(IReadOnlyList<string> extraArgs)
        {
            lock (tailLock) tail.Clear();
            var info = new ProcessStartInfo
            {
                FileName = startInfo.FileName,
                WorkingDirectory = startInfo.WorkingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var argument in startInfo.ArgumentList) info.ArgumentList.Add(argument);
            foreach (var argument in spec.Arguments) info.ArgumentList.Add(argument);
            foreach (var argument in extraArgs) info.ArgumentList.Add(argument);

            using var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => OnLine(e.Data);
            process.ErrorDataReceived += (_, e) => OnLine(e.Data);

            try
            {
                if (!process.Start()) throw new ServerCoreException("安装器进程启动失败");
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            catch (Exception ex) when (ex is not ServerCoreException)
            {
                throw new ServerCoreException("启动安装器失败：" + ex.Message, ex);
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(spec.TimeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                process.WaitForExitAsync(linked.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
                if (timeout.IsCancellationRequested)
                    throw new ServerCoreException($"安装器超时（{spec.TimeoutSeconds} 秒），请检查网络后重试");
                throw;
            }

            string lines;
            lock (tailLock) lines = string.Join('\n', tail);
            return (process.ExitCode, lines);
        }

        var (exitCode, outputTail) = RunOnce(spec.MirrorUrl is null
            ? Array.Empty<string>()
            : ["--mirror", spec.MirrorUrl]);

        // 镜像缺文件 / 不可达时，安装器会以网络错误退出；此时退回官方源再跑一次。
        if (exitCode != 0 && spec.MirrorUrl is not null && LooksLikeNetworkFailure(outputTail))
        {
            onOutput?.Invoke("镜像源失败，改回官方源重试……");
            (exitCode, outputTail) = RunOnce(Array.Empty<string>());
        }

        if (exitCode != 0)
        {
            throw new ServerCoreException(
                $"安装器执行失败（退出码 {exitCode}）。\n{outputTail}".TrimEnd());
        }

        return DetectInstalled(serverDirectory);
    }

    /// <summary>安装器输出里是否体现了网络层面的失败（镜像不可达 / 缺文件 / 超时）。</summary>
    private static bool LooksLikeNetworkFailure(string output)
    {
        if (string.IsNullOrEmpty(output)) return false;
        foreach (var marker in new[] { "SocketTimeoutException", "UnknownHostException", "ConnectException", "SSLHandshakeException", "Connection reset", "timed out", "Could not download" })
        {
            if (output.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>
    /// 按安装器自带的 <c>install_profile.json</c> 把依赖库预下载到 <c>libraries\</c>。
    /// <para>
    /// 为什么需要这一步：安装器的 <c>--mirror</c> 只改 Forge 自家的 maven 地址，NeoForge 的
    /// <c>maven.neoforged.net</c> 仍然直连；国内直连基本超时，安装必然失败。
    /// 安装器下载前会检查目标文件是否已存在，所以只要我们把文件按 <c>path</c> 放到位，
    /// 它就会跳过网络请求，只下 Minecraft 本体（那个走 Mojang CDN，可正常访问）。
    /// 镜像源缺失某个文件时自动退回该文件的原始地址。
    /// </para>
    /// </summary>
    private static void PrefetchLibraries(string serverDirectory, string installerPath, ServerInstallerSpec spec,
        Action<int, int, string>? onProgress, CancellationToken cancellationToken)
    {
        if (spec.MirrorUrl is null) return; // 没有镜像配置时不干预，交给安装器自己处理

        List<(string Path, string Url, long Size)> items;
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(installerPath);
            var entry = zip.GetEntry("install_profile.json") ?? zip.GetEntry("version.json");
            if (entry is null) return;

            using var stream = entry.Open();
            using var document = System.Text.Json.JsonDocument.Parse(stream);
            if (!document.RootElement.TryGetProperty("libraries", out var libraries)
                || libraries.ValueKind != System.Text.Json.JsonValueKind.Array)
                return;

            items = new List<(string, string, long)>();
            foreach (var library in libraries.EnumerateArray())
            {
                if (!library.TryGetProperty("downloads", out var downloads)
                    || !downloads.TryGetProperty("artifact", out var artifact))
                    continue;
                var path = artifact.TryGetProperty("path", out var pathValue) ? pathValue.GetString() : null;
                var url = artifact.TryGetProperty("url", out var urlValue) ? urlValue.GetString() : null;
                var size = artifact.TryGetProperty("size", out var sizeValue)
                           && sizeValue.ValueKind == System.Text.Json.JsonValueKind.Number
                    ? sizeValue.GetInt64()
                    : -1L;
                if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(url)) continue;
                items.Add((path!, url!, size));
            }
        }
        catch (Exception ex)
        {
            // 读不了清单就当没有：让安装器自己跑，失败信息由它给出
            return;
        }

        if (items.Count == 0) return;

        var mirrorRoot = spec.MirrorUrl!.TrimEnd('/');
        // BMC 镜像对没有 User-Agent 的请求直接返 403，所以必须带上 UA；
        // 连接超时单独收紧，避免某个源不通时把整轮预下载拖到分钟级。
        using var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate
        };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0 Safari/537.36");

        var finished = 0;
        var failures = new List<string>();
        foreach (var (relativePath, sourceUrl, size) in items)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = Path.Combine(serverDirectory, "libraries",
                relativePath.Replace('/', Path.DirectorySeparatorChar));

            if (File.Exists(target) && (size <= 0 || new FileInfo(target).Length == size))
            {
                onProgress?.Invoke(++finished, items.Count, Path.GetFileName(relativePath));
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var mirrorUrl = mirrorRoot + "/" + relativePath;
            // 镜像优先、原地址兜底，最后再给镜像一次机会（单个请求抖动不该让整次安装失败）
            var candidates = new List<string> { mirrorUrl };
            if (!string.Equals(sourceUrl, mirrorUrl, StringComparison.OrdinalIgnoreCase)) candidates.Add(sourceUrl);
            candidates.Add(mirrorUrl);

            string? lastError = null;
            var downloaded = false;
            foreach (var url in candidates)
            {
                for (var attempt = 0; attempt < 2 && !downloaded; attempt++)
                {
                    try
                    {
                        using var response = http
                            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                            .GetAwaiter().GetResult();
                        response.EnsureSuccessStatusCode();
                        using (var file = File.Create(target))
                        using (var body = response.Content.ReadAsStreamAsync(cancellationToken).GetAwaiter().GetResult())
                            body.CopyTo(file);
                        downloaded = true;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        lastError = $"{url} → {ex.Message}";
                    }
                }
                if (downloaded) break;
            }

            if (!downloaded)
            {
                // 单个库失败不立刻中断：继续把其余文件补齐，最后统一报错，
                // 这样重试时只需要补缺的那几个文件。
                failures.Add($"{relativePath}（{lastError}）");
            }
            onProgress?.Invoke(++finished, items.Count, Path.GetFileName(relativePath));
        }

        if (failures.Count > 0)
        {
            var detail = string.Join("\n", failures.Take(5));
            var more = failures.Count > 5 ? $"\n其余 {failures.Count - 5} 项省略" : "";
            throw new ServerCoreException($"安装器依赖下载失败 {failures.Count} 项，已下载的部分会保留：\n{detail}{more}");
        }
    }

    /// <summary>按磁盘产物判断启动入口：优先 run.bat，其次 forge / neoforge 主 jar。</summary>
    public static ServerInstallResult DetectInstalled(string serverDirectory)
    {
        foreach (var script in new[] { "run.bat", "run.sh" })
        {
            if (File.Exists(Path.Combine(serverDirectory, script)))
                return new ServerInstallResult(script, true);
        }

        var candidates = Directory.EnumerateFiles(serverDirectory, "*.jar")
            .Select(Path.GetFileName)
            .Where(name => name is not null)
            .Select(name => name!)
            .Where(name => name.StartsWith("forge-", StringComparison.OrdinalIgnoreCase)
                           || name.StartsWith("neoforge-", StringComparison.OrdinalIgnoreCase))
            .Where(name => !name.Contains("installer", StringComparison.OrdinalIgnoreCase))
            .Where(name => !name.Contains("sources", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(name => new FileInfo(Path.Combine(serverDirectory, name)).Length)
            .ToList();
        if (candidates.Count > 0) return new ServerInstallResult(candidates[0], false);

        throw new ServerCoreException("安装器执行完成，但没有找到 run.bat 或 Forge/NeoForge 主 jar");
    }
}