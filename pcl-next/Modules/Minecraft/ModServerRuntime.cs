using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MeloongCore;
using PCL.Download.Servers;
using PCLCS;

namespace PCL
{
    /// <summary>
    /// 单个服务器进程的运行时：启动、停止、控制台输出与运行时长。
    /// 同一时间只管理一个服务器进程。
    /// </summary>
    public static class ModServerRuntime
    {
        private static readonly object Sync = new();
        private static readonly StringBuilder LogBuilder = new();
        private static Process? _process;
        private static ModServer? _server;
        private static bool _initializationRun;

        /// <summary>首次初始化允许的最长等待时间。慢网络下 Paper 还要下载原版 jar，30 秒远远不够。</summary>
        public const int InitializationTimeoutSeconds = 300;

        public static event Action<string>? OutputReceived;
        public static event Action? StateChanged;

        public static bool IsRunning(ModServer? server = null)
        {
            lock (Sync)
            {
                if (_process is null || _process.HasExited) return false;
                return server is null || (_server is not null && PathUtils.IsSame(_server.Path, server.Path));
            }
        }

        public static DateTimeOffset? StartedAt { get; private set; }

        public static string LogText
        {
            get
            {
                lock (Sync) return LogBuilder.ToString();
            }
        }

        public static string GetLogTail(int maxLines = 300)
        {
            var lines = LogText.Split('\n');
            return lines.Length <= maxLines ? LogText : string.Join('\n', lines[^maxLines..]);
        }

        public static void ClearLog()
        {
            lock (Sync) LogBuilder.Clear();
        }

        /// <summary>检查端口是否可绑定；被占用时返回 false。</summary>
        public static bool IsPortAvailable(int port)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                listener.Stop();
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 端口是否被系统保留（绑定被「拒绝访问」而不是「已被占用」）。
        /// 常见于开启 Hyper-V / WSL / Docker Desktop 后：系统把 25471–25670 这类区间写进了
        /// <c>netsh int ipv4 show excludedportrange</c>，此时没有任何进程在监听，但端口就是绑不上。
        /// </summary>
        public static bool IsPortReserved(int port)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                listener.Stop();
                return false;
            }
            catch (SocketException ex)
            {
                return ex.SocketErrorCode == SocketError.AccessDenied;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>从 <paramref name="start"/> 开始找一个能绑定的端口，找不到返回 null。</summary>
        public static int? FindAvailablePort(int start, int maxTries = 300)
        {
            var from = Math.Clamp(start, 1024, 65535);
            var to = Math.Min(65535, from + maxTries);
            for (var port = from; port <= to; port++)
            {
                if (IsPortAvailable(port)) return port;
            }
            return null;
        }

        /// <summary>
        /// 启动服务器。normal 模式启动后立即返回；初始化模式会等待服务器自行退出（通常是 EULA 未同意）。
        /// </summary>
        public static async Task<ServerRunResult> StartAsync(ModServer server, bool initializeOnly, CancellationToken cancellationToken = default)
        {
            if (IsRunning()) throw new ServerCoreException("已有服务器正在运行，请先停止它");

            var metadata = server.Metadata;
            if (!File.Exists(server.JarPath))
                throw new ServerCoreException($"找不到服务端 jar：{server.JarPath}");

            if (!initializeOnly && !ServerLayout.IsEulaAccepted(server.Path))
                throw new ServerCoreException("尚未同意 Minecraft EULA，请先在启动选项卡中完成初始化");

            var javaPath = ResolveJava(metadata, out var javaMajor);
            metadata.JavaPath = javaPath;
            metadata.JavaMajor = javaMajor;
            server.Save();

            // Forge / NeoForge 1.17+ 的启动入口是 run.bat：内部由 win_args.txt 拼系统属性，
            // 不能再按 -jar 处理，必须交给 cmd 执行脚本。
            var isScript = ServerLayout.IsScriptLauncher(metadata.Jar);
            var settings = ServerLayout.ReadSettings(server.Path, new ServerLaunchSettings
            {
                MemoryMinMb = metadata.MemoryMinMb,
                MemoryMaxMb = metadata.MemoryMaxMb,
                Port = metadata.Port,
                JavaPath = javaPath
            });
            ServerLayout.EnsureServerProperties(server.Path, settings);
            // 脚本模式下内存由 user_jvm_args.txt 承载，每次启动按当前设置重写，避免设置页改了内存不生效
            if (isScript) ServerLayout.WriteJvmArguments(server.Path, settings);

            IReadOnlyList<string> args;
            string executable;
            if (isScript && ServerLayout.TryReadScriptArguments(server.Path, metadata.Jar) is { } scriptArgs)
            {
                // 优先直接执行 java @user_jvm_args.txt @.../win_args.txt：
                // run.bat 末尾的 pause 在重定向 stdin 时会一直等输入，不能交给 cmd。
                executable = javaPath;
                args = scriptArgs;
            }
            else if (isScript)
            {
                executable = "cmd.exe";
                args = ["/c", metadata.Jar, "nogui"];
            }
            else
            {
                executable = javaPath;
                args = ServerLayout.BuildJavaArguments(settings, metadata.Jar);
            }

            var startInfo = new ProcessStartInfo
            {
                FileName = executable,
                WorkingDirectory = server.Path,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            foreach (var arg in args) startInfo.ArgumentList.Add(arg);

            lock (Sync)
            {
                LogBuilder.Clear();
                LogBuilder.AppendLine($"[PCL] 启动 {server.CoreDisplay}（{server.Name}）");
                LogBuilder.AppendLine($"[PCL] 目录 {server.Path.TrimEnd('\\')}，端口 {settings.Port}，模式 {(initializeOnly ? "初始化" : "正式")}");
                LogBuilder.AppendLine($"[PCL] {startInfo.FileName} {string.Join(' ', args)}");
            }

            Process process;
            try
            {
                process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
                process.OutputDataReceived += (_, e) => AppendLine(e.Data);
                process.ErrorDataReceived += (_, e) => AppendLine(e.Data);
                process.Exited += (_, _) => OnProcessExited(process, initializeOnly);
                if (!process.Start()) throw new ServerCoreException("服务器进程启动失败");
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            catch (Exception ex) when (ex is not ServerCoreException)
            {
                throw new ServerCoreException("启动服务器失败：" + ex.Message, ex);
            }

            lock (Sync)
            {
                _process = process;
                _server = server;
                _initializationRun = initializeOnly;
                StartedAt = DateTimeOffset.Now;
            }

            if (!initializeOnly)
            {
                metadata.LastStartedAt = DateTimeOffset.Now;
                metadata.LaunchCount++;
                server.Save();
                StateChanged?.Invoke();
                return new ServerRunResult(-1, LogText, false);
            }

            // 初始化运行：等待服务器写完 eula.txt 后自行退出。
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(InitializationTimeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
            try
            {
                await process.WaitForExitAsync(linked.Token);
                var timedOut = timeout.IsCancellationRequested;
                if (timedOut && !process.HasExited)
                {
                    try { process.Kill(true); } catch { }
                }
                return new ServerRunResult(process.HasExited ? process.ExitCode : -1, LogText, timedOut);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
                throw;
            }
            finally
            {
                lock (Sync)
                {
                    // 只清理自己这次启动留下的状态：进程秒退时 Exited 事件可能晚于新一次启动，
                    // 无条件清空会把新一轮运行状态一起抹掉。
                    if (ReferenceEquals(_process, process))
                    {
                        _process = null;
                        _server = null;
                        _initializationRun = false;
                        StartedAt = null;
                    }
                }
                StateChanged?.Invoke();
            }
        }

        public static async Task StopAsync()
        {
            Process? process;
            lock (Sync)
            {
                process = _process;
            }
            if (process is null || process.HasExited) return;

            try
            {
                process.StandardInput.WriteLine("stop");
                process.StandardInput.Flush();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await process.WaitForExitAsync(timeout.Token);
            }
            catch
            {
                try { if (!process.HasExited) process.Kill(true); } catch { }
            }
        }

        public static void SendCommand(string command)
        {
            lock (Sync)
            {
                if (_process is null || _process.HasExited)
                    throw new ServerCoreException("服务器没有在运行");
                _process.StandardInput.WriteLine(command);
                _process.StandardInput.Flush();
            }
        }

        /// <summary>向控制台日志追加一条 PCL 系统提示（不受有无进程影响，供自动任务等后台功能使用）。</summary>
        public static void PostSystemMessage(string message)
        {
            if (!string.IsNullOrWhiteSpace(message)) AppendLine("[PCL] " + message);
        }

        private static void OnProcessExited(Process process, bool initialization)
        {
            ModServer? server;
            lock (Sync)
            {
                server = _server;
                if (ReferenceEquals(_process, process))
                {
                    _process = null;
                    _server = null;
                    _initializationRun = false;
                    StartedAt = null;
                }
            }
            AppendLine($"[PCL] 服务器进程已退出（代码 {SafeExitCode(process)}）");
            if (!initialization && server is not null) FinishRuntime(server);
            StateChanged?.Invoke();
        }

        private static void FinishRuntime(ModServer server)
        {
            try
            {
                var metadata = server.Metadata;
                var now = DateTimeOffset.Now;
                metadata.LastStoppedAt = now;
                if (metadata.LastStartedAt is { } started)
                {
                    var seconds = Math.Max(0, (long)(now - started).TotalSeconds);
                    metadata.TotalRuntimeSeconds += seconds;
                }
                server.Save();
            }
            catch (Exception ex)
            {
                Logger.Warn(ex, "更新服务器运行时长失败");
            }
        }

        private static void AppendLine(string? line)
        {
            if (string.IsNullOrEmpty(line)) return;
            lock (Sync)
            {
                LogBuilder.AppendLine(line);
                // 防止长时间运行把内存吃光，只保留最近 20000 行。
                if (LogBuilder.Length > 1_000_000)
                {
                    var text = LogBuilder.ToString();
                    var index = text.IndexOf('\n', Math.Max(0, text.Length - 600_000));
                    if (index >= 0)
                    {
                        LogBuilder.Clear();
                        LogBuilder.Append(text[(index + 1)..]);
                    }
                }
            }
            OutputReceived?.Invoke(line);
        }

        private static int SafeExitCode(Process process)
        {
            try { return process.ExitCode; } catch { return -1; }
        }

        /// <summary>选 Java：优先元数据指定的路径，其次按 MC 版本要求从已登记 Java 中挑最接近的。</summary>
        private static string ResolveJava(ModServerMetadata metadata, out int major)
        {
            if (!string.IsNullOrWhiteSpace(metadata.JavaPath))
            {
                var configured = metadata.JavaPath!;
                if (File.Exists(configured))
                {
                    major = metadata.JavaMajor;
                    return configured;
                }
                if (Directory.Exists(configured))
                {
                    var exe = Path.Combine(configured, "bin", "java.exe");
                    if (File.Exists(exe)) { major = metadata.JavaMajor; return exe; }
                    exe = Path.Combine(configured, "java.exe");
                    if (File.Exists(exe)) { major = metadata.JavaMajor; return exe; }
                }
            }

            var required = ServerCoreCatalog.RequiredJavaMajor(metadata.MinecraftVersion);
            var candidates = Configs.JavaList.Get()?
                .Where(j => j.Version is not null && j.Version.Major >= required)
                .OrderBy(j => Math.Abs(j.Version!.Major - required))
                .ThenByDescending(j => j.Version!.Major)
                .ToList();
            var java = candidates?.FirstOrDefault();
            if (java is not null && File.Exists(java.JavaExePath))
            {
                major = java.Version?.Major ?? required;
                return java.JavaExePath;
            }

            major = required;
            return "java";
        }
    }

    public sealed record ServerRunResult(int ExitCode, string Log, bool TimedOut);
}
