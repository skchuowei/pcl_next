using System.Diagnostics;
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
        Action<string>? onOutput = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(javaExe);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverDirectory);
        ArgumentNullException.ThrowIfNull(spec);

        var installerPath = Path.Combine(serverDirectory, spec.InstallerFileName);
        if (!File.Exists(installerPath))
            throw new ServerCoreException($"安装器不存在：{spec.InstallerFileName}");

        if (Path.IsPathRooted(javaExe) && !File.Exists(javaExe))
            throw new ServerCoreException($"找不到 Java：{javaExe}");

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
        foreach (var argument in spec.Arguments) startInfo.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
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

        if (process.ExitCode != 0)
        {
            string lastLines;
            lock (tailLock) lastLines = string.Join('\n', tail);
            throw new ServerCoreException(
                $"安装器执行失败（退出码 {process.ExitCode}）。\n{lastLines}".TrimEnd());
        }

        return DetectInstalled(serverDirectory);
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