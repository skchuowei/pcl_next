using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using PCL.Core.Link;

namespace PCL.NextLink;

/// <summary>
/// NextLink —— 基于 EasyTier 的独立 Next 联机应用（命令行 + 启动器传参接口）。
/// <para>
/// 与 GUI 内的联机页共用 <c>PCL.Core.Link</c> 内核（<see cref="PclLinkSession"/> 等），
/// 对外只暴露两样东西：命令行参数 + 一行行 JSON 事件（NDJSON），
/// 其它启动器只要「下载 NextLink.exe → 传 --join 邀请码 → 读 ready 事件里的 address」即可加入 Next 大厅，
/// 不需要自己实现 EasyTier / 大厅协议。
/// </para>
/// </summary>
internal static class Program
{
    private const string AppVersion = "1.0.0";
    private const string ProtocolVersion = "1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "mode", "port", "local-port", "direct", "wait", "workdir", "ready-file", "overlay-ip",
        "peer", "protocol", "name", "secret", "prefix", "config", "log", "join"
    };

    private static readonly HashSet<string> FlagOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "json", "help", "version", "show"
    };

    private static bool _json;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetHandleInformation(nint hObject, uint dwMask, uint dwFlags);

    /// <summary>
    /// 把本进程的标准输入/输出/错误句柄标成「不可继承」。
    /// <para>
    /// 否则后台常驻的联机核心（cmd → easytier-core）会继承调用方（启动器）给 NextLink 的 stdout 管道写端，
    /// NextLink 退出后管道仍不 EOF，启动器若用 ReadToEnd 之类等结束就会一直卡住。
    /// </para>
    /// </summary>
    private static void DetachStdHandlesFromInheritance()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            foreach (int id in new[] { -10, -11, -12 }) // STD_INPUT / STD_OUTPUT / STD_ERROR
            {
                nint handle = GetStdHandle(id);
                if (handle != 0 && handle != -1)
                    SetHandleInformation(handle, 1 /* HANDLE_FLAG_INHERIT */, 0);
            }
        }
        catch
        {
            // 拿不到句柄（例如无控制台宿主）时忽略，不影响主流程
        }
    }

    public static async Task<int> Main(string[] args)
    {
        DetachStdHandlesFromInheritance();
        try { Console.OutputEncoding = new UTF8Encoding(false); } catch { /* 某些宿主重定向时不允许改编码，忽略 */ }
        return await RunAsync(args).ConfigureAwait(false);
    }

    private static async Task<int> RunAsync(string[] args)
    {
        ParsedArgs parsed;
        try
        {
            parsed = ParsedArgs.Parse(args, ValueOptions, FlagOptions);
        }
        catch (UsageException ex)
        {
            return WriteError("bad_argument", ex.Message);
        }

        _json = parsed.Flag("json");
        string command = parsed.Positionals.Count > 0 ? parsed.Positionals[0].ToLowerInvariant() : "";

        if (parsed.Flag("version") || command == "version")
        {
            Console.WriteLine($"NextLink {AppVersion}（协议 v{ProtocolVersion}，EasyTier {PclLinkEasyTier.Version}）");
            return 0;
        }
        if (parsed.Flag("help") || command is "help" or "-h")
        {
            Console.WriteLine(Usage);
            return 0;
        }

        // 顶层 --join <邀请码> 作为 join 的别名：启动器最常用的传参形态
        if (command.Length == 0 && parsed.Get("join") is not null)
            command = "join";

        try
        {
            switch (command)
            {
                case "":
                    return Environment.UserInteractive && !Console.IsInputRedirected
                        ? await InteractiveAsync().ConfigureAwait(false)
                        : ShowHelp();
                case "modes":
                    return Modes(parsed);
                case "config":
                    return Config(parsed);
                case "join":
                    return await JoinAsync(parsed).ConfigureAwait(false);
                case "create":
                    return await CreateAsync(parsed).ConfigureAwait(false);
                case "status":
                    return await StatusAsync(parsed).ConfigureAwait(false);
                case "stop":
                    return Stop(parsed);
                case "tunnel":
                    return await TunnelAsync(parsed).ConfigureAwait(false);
                case "link":
                    // PclLinkSession.StartGateTunnel 会以「<exe> link tunnel --config ... --log ...」拉起常驻子进程
                    if (parsed.Positionals.Count > 1 &&
                        string.Equals(parsed.Positionals[1], "tunnel", StringComparison.OrdinalIgnoreCase))
                        return await TunnelAsync(parsed).ConfigureAwait(false);
                    return ShowHelp();
                default:
                    return WriteError("bad_argument",
                        $"未知命令「{command}」，可用：join / create / status / stop / modes / config / help");
            }
        }
        catch (UsageException ex)
        {
            return WriteError("bad_argument", ex.Message);
        }
        catch (TimeoutException ex)
        {
            return WriteError("timeout", ex.Message);
        }
        catch (OperationCanceledException)
        {
            return WriteError("cancelled", "已取消");
        }
        catch (ArgumentException ex)
        {
            return WriteError("bad_argument", ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return WriteError("link_failed", ex.Message);
        }
        catch (Exception ex)
        {
            return WriteError("internal", ex.Message);
        }
    }

    private static int ShowHelp()
    {
        Console.WriteLine(Usage);
        return 0;
    }

    private const string Usage = """
        NextLink —— 基于 EasyTier 的独立 Next 联机应用（命令行 + 启动器传参）

        用法：
          NextLink join <邀请码> [选项]          加入大厅；就绪后输出连接地址并退出（联机核心留在后台）
          NextLink create --port <端口> [选项]   创建大厅（房主）
          NextLink status [--json]               查看当前会话
          NextLink stop [--json]                 停止当前会话
          NextLink modes [--json]                列出联机方式与功能完成度
          NextLink config [选项]                 查看 / 设置默认联机方式
          NextLink help | --version

        启动器传参（协议 v1）：
          NextLink.exe --join <邀请码> --json [--port 25565]
          · 就绪时 stdout 输出一行：{"event":"ready","address":"127.0.0.1:25565",...}
          · 失败时 stdout 输出一行：{"event":"error","code":"...","message":"..."}，退出码非 0
          · 也可以加 --ready-file <路径>，就绪时把 ready 事件写入该文件（对启动器最稳）

        选项：
          --mode <next|ce|terracotta>   联机方式（默认取 config 里的设置，首次为 next）
          --port <1-65535>              房主侧 MC 端口（加入时可不填：房主大厅协议会自动告知）
          --local-port <1-65535>        本地监听端口（默认 25565；被占用时自动顺延）
          --direct <ip:port>            直连兜底：公共节点不可达时指向房主地址
          --wait <秒>                   等待超时（join 默认 60，create 默认 20）
          --workdir <目录>              数据目录（默认 %APPDATA%\PCL，与启动器共用 EasyTier）
          --overlay-ip <ip>             房主在 overlay 里的固定地址（默认 10.114.114.114）
          --peer <url>                  追加 EasyTier 节点（可重复）
          --protocol tcp|udp            协议偏好（默认 tcp）
          --name/--secret/--prefix      create 时自定义邀请码各段（5 位 / 5 位 / 8 位十六进制）
          --json                        机器可读输出（NDJSON，一行一个事件）
          --ready-file <路径>           就绪时把 ready 事件 JSON 写入该文件

        退出码：0 成功；1 内部错误；2 参数错误；3 联机方式未实现；4 超时；5 联机失败；6 已取消
        """;

    // ── 邀请码 / 端口归一化 ────────────────────────────────────────────────

    private static string? NormalizeCodePart(string? value, int length, string label, bool hex = false)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string text = value.Trim().ToUpperInvariant();
        bool ok = text.Length == length && text.All(c =>
            hex ? char.IsAsciiHexDigit(c) : "ABCDEFGHJKMNPQRSTUVWXYZ23456789".IndexOf(c) >= 0);
        if (!ok)
            throw new UsageException($"起的{label}不合法：需 {length} 位" +
                                     (hex ? "十六进制" : "无歧义字母数字（去掉 0/O、1/I/L）"));
        return hex ? text.ToLowerInvariant() : text;
    }

    private static string NormalizeProtocol(string? value)
        => string.Equals(value, "udp", StringComparison.OrdinalIgnoreCase) ? "udp" : "tcp";

    // ── 输出 ───────────────────────────────────────────────────────────────

    private static void EmitStatus(string message)
    {
        if (_json)
            EmitEvent("status", ("message", message));
        else
            Console.WriteLine(message);
    }

    private static void EmitEvent(string eventName, params (string Key, object? Value)[] fields)
    {
        JsonObject obj = new() { ["event"] = eventName };
        foreach ((string key, object? value) in fields)
        {
            if (value is null) continue;
            obj[key] = value switch
            {
                bool b => JsonValue.Create(b),
                int i => JsonValue.Create(i),
                long l => JsonValue.Create(l),
                string s => JsonValue.Create(s),
                _ => JsonValue.Create(value.ToString())
            };
        }
        Console.WriteLine(obj.ToJsonString(JsonOptions));
    }

    private static int WriteError(string code, string message)
    {
        if (_json)
        {
            EmitEvent("error", ("code", code), ("message", message));
        }
        else
        {
            Console.Error.WriteLine("错误：" + message);
        }
        return code switch
        {
            "bad_argument" => 2,
            "mode_not_implemented" => 3,
            "timeout" => 4,
            "link_failed" or "no_session" => 5,
            "cancelled" => 6,
            _ => 1
        };
    }

    private static void WriteReadyFile(ParsedArgs parsed, JsonObject ready)
    {
        string? path = parsed.Get("ready-file");
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            string full = Path.GetFullPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, ready.ToJsonString(JsonOptions), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            EmitStatus("写入 --ready-file 失败：" + ex.Message);
        }
    }

    // ── 参数辅助 ───────────────────────────────────────────────────────────

    private static string ResolveWorkDir(ParsedArgs parsed)
    {
        string? w = parsed.Get("workdir");
        return string.IsNullOrWhiteSpace(w) ? NextLinkConfig.DefaultWorkDir : Path.GetFullPath(w);
    }

    private static PclLinkMode ResolveRequestedMode(ParsedArgs parsed, NextLinkConfig config)
    {
        string? raw = parsed.Get("mode");
        if (string.IsNullOrWhiteSpace(raw)) return config.ResolveMode();
        if (!PclLinkModes.TryParse(raw, out PclLinkMode mode))
            throw new UsageException($"未知联机方式「{raw}」，可用：next / ce / terracotta（详见 NextLink modes）");
        return mode;
    }

    private static bool RequireImplemented(PclLinkMode mode)
    {
        PclLinkModeInfo info = PclLinkModes.Get(mode);
        if (info.Implemented) return true;
        WriteError("mode_not_implemented",
            $"联机方式「{info.Name}」功能完成度：{info.CompletionLabel}（{info.Percent}%）—— {info.Summary} 请改用 --mode next。");
        return false;
    }

    // ── modes ──────────────────────────────────────────────────────────────

    private static int Modes(ParsedArgs parsed)
    {
        string workDir = ResolveWorkDir(parsed);
        NextLinkConfig config = NextLinkConfig.Load(workDir);
        PclLinkMode current = config.ResolveMode();

        if (_json)
        {
            JsonArray array = new();
            foreach (PclLinkModeInfo info in PclLinkModes.All)
            {
                array.Add(new JsonObject
                {
                    ["id"] = info.Id,
                    ["name"] = info.Name,
                    ["completion"] = info.CompletionLabel,
                    ["percent"] = info.Percent,
                    ["implemented"] = info.Implemented,
                    ["current"] = info.Mode == current,
                    ["summary"] = info.Summary
                });
            }
            JsonObject obj = new()
            {
                ["event"] = "modes",
                ["current"] = PclLinkModes.Get(current).Id,
                ["modes"] = array
            };
            Console.WriteLine(obj.ToJsonString(JsonOptions));
            return 0;
        }

        Console.WriteLine($"联机方式（* 为当前默认；配置：{NextLinkConfig.ConfigPath(workDir)}）：");
        foreach (PclLinkModeInfo info in PclLinkModes.All)
        {
            string mark = info.Mode == current ? "*" : " ";
            Console.WriteLine($"  {mark} {info.Id,-11} {info.Name}　[{info.CompletionLabel} {info.Percent}%]");
            Console.WriteLine($"      {info.Summary}");
        }
        return 0;
    }

    // ── config ─────────────────────────────────────────────────────────────

    private static int Config(ParsedArgs parsed)
    {
        string workDir = ResolveWorkDir(parsed);
        NextLinkConfig config = NextLinkConfig.Load(workDir);
        bool changed = false;
        string? warning = null;

        string? modeText = parsed.Get("mode");
        if (modeText is not null)
        {
            if (!PclLinkModes.TryParse(modeText, out PclLinkMode mode))
                throw new UsageException($"未知联机方式「{modeText}」，可用：next / ce / terracotta");
            config.Mode = PclLinkModes.Get(mode).Id;
            PclLinkModeInfo info = PclLinkModes.Get(mode);
            if (!info.Implemented)
                warning = $"注意：「{info.Name}」功能完成度 {info.CompletionLabel}（{info.Percent}%），选中后加入 / 创建会被拒绝，直到该方式实现。";
            changed = true;
        }

        int? localPort = parsed.GetInt("local-port", "本地端口");
        if (localPort is not null)
        {
            if (localPort is < 1 or > 65535) throw new UsageException("--local-port 需在 1~65535 之间");
            config.LocalPort = localPort.Value;
            changed = true;
        }

        int? wait = parsed.GetInt("wait", "等待秒数");
        if (wait is not null)
        {
            if (wait is < 5 or > 600) throw new UsageException("--wait 需在 5~600 秒之间");
            config.WaitSeconds = wait.Value;
            changed = true;
        }

        string? direct = parsed.Get("direct");
        if (direct is not null)
        {
            config.Direct = direct.Trim();
            changed = true;
        }

        string? overlayIp = parsed.Get("overlay-ip");
        if (overlayIp is not null)
        {
            config.OverlayIp = overlayIp.Trim();
            changed = true;
        }

        if (changed) config.Save(workDir);

        PclLinkModeInfo current = PclLinkModes.Get(config.ResolveMode());
        if (_json)
        {
            JsonObject obj = new()
            {
                ["event"] = "config",
                ["changed"] = changed,
                ["path"] = NextLinkConfig.ConfigPath(workDir),
                ["mode"] = current.Id,
                ["modeName"] = current.Name,
                ["completion"] = current.CompletionLabel,
                ["percent"] = current.Percent,
                ["implemented"] = current.Implemented,
                ["localPort"] = config.LocalPort,
                ["waitSeconds"] = config.WaitSeconds,
                ["direct"] = config.Direct,
                ["overlayIp"] = config.OverlayIp
            };
            if (warning is not null) obj["warning"] = warning;
            Console.WriteLine(obj.ToJsonString(JsonOptions));
            return 0;
        }

        if (changed) Console.WriteLine("已保存：" + NextLinkConfig.ConfigPath(workDir));
        if (warning is not null) Console.WriteLine(warning);
        Console.WriteLine($"联机方式：{current.Name}（{current.Id}）[{current.CompletionLabel} {current.Percent}%]");
        Console.WriteLine($"本地端口：{config.LocalPort}　等待超时：{config.WaitSeconds} 秒　overlay：{config.OverlayIp}" +
                          (string.IsNullOrWhiteSpace(config.Direct) ? "" : $"　直连兜底：{config.Direct}"));
        return 0;
    }

    // ── join ───────────────────────────────────────────────────────────────

    private static async Task<int> JoinAsync(ParsedArgs parsed)
    {
        string workDir = ResolveWorkDir(parsed);
        NextLinkConfig config = NextLinkConfig.Load(workDir);

        string rawCode = parsed.Get("join")
                         ?? (parsed.Positionals.Count > 1 ? parsed.Positionals[1] : "");
        if (string.IsNullOrWhiteSpace(rawCode))
            throw new UsageException("join 需要邀请码：NextLink join <邀请码>（或 NextLink --join <邀请码>）");

        PclLinkMode mode = ResolveRequestedMode(parsed, config);
        if (!RequireImplemented(mode)) return 3;

        string code = PclLinkCode.ExtractCode(rawCode);
        if (!PclLinkCode.TryParse(code, out _))
            throw new UsageException("邀请码格式不正确：NextLink 当前只支持 Next 大厅短码（形如 XXXXX-XXXXX-xxxxxxxx）");

        int wait = parsed.GetInt("wait", "等待秒数") ?? config.WaitSeconds;
        if (wait is < 5 or > 600) throw new UsageException("--wait 需在 5~600 秒之间");

        int localPort = parsed.GetInt("local-port", "本地端口") ?? config.LocalPort;
        if (localPort is < 1 or > 65535) throw new UsageException("--local-port 需在 1~65535 之间");
        if (!PclLinkEasyTier.IsPortUsable(localPort))
        {
            int original = localPort;
            localPort = PclLinkEasyTier.FindFreePort(localPort);
            EmitStatus($"本地端口 {original} 已被占用，改用 {localPort}");
        }

        string? direct = parsed.Get("direct");
        if (string.IsNullOrWhiteSpace(direct) && !string.IsNullOrWhiteSpace(config.Direct))
            direct = config.Direct;

        PclLinkSession.JoinOptions options = new()
        {
            Code = code,
            ServicePort = parsed.GetInt("port", "端口"),
            LocalPort = localPort,
            OverlayIp = parsed.Get("overlay-ip") ?? config.OverlayIp,
            Direct = string.IsNullOrWhiteSpace(direct) ? null : direct,
            Protocol = NormalizeProtocol(parsed.Get("protocol")),
            Peers = parsed.GetAll("peer"),
            WaitSeconds = wait
        };

        using CancellationTokenSource cts = new();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            EmitStatus("正在加入大厅……");
            PclLinkSession.LinkState state;
            try
            {
                state = await PclLinkSession.JoinAsync(workDir, options, EmitStatus, cts.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                // 超时/取消/握手失败时把已拉起的联机核心停掉，别留残留节点占着端口
                try { PclLinkSession.Stop(workDir, out _); } catch { /* 清理失败不掩盖原始异常 */ }
                throw;
            }

            JsonObject ready = new()
            {
                ["event"] = "ready",
                ["command"] = "join",
                ["mode"] = "next",
                ["address"] = $"127.0.0.1:{state.LocalJoinPort}",
                ["host"] = "127.0.0.1",
                ["port"] = state.LocalJoinPort,
                ["remotePort"] = state.ServicePort,
                ["network"] = state.NetworkName,
                ["inviteCode"] = state.InviteCode,
                ["gate"] = state.GatePort > 0,
                ["startedAt"] = state.StartedAt
            };
            WriteReadyFile(parsed, ready);
            if (_json)
            {
                Console.WriteLine(ready.ToJsonString(JsonOptions));
            }
            else
            {
                Console.WriteLine($"已加入大厅：{state.NetworkName}");
                if (state.GatePort > 0)
                    Console.WriteLine($"准入网关：已认证并建立隧道（本地 {state.LocalJoinPort} → 房主网关 {state.GatePort}）");
                else
                    Console.WriteLine($"本地转发：127.0.0.1:{state.LocalJoinPort} → {state.OverlayIp}:{state.ServicePort}");
                Console.WriteLine($"游戏内连接地址：127.0.0.1:{state.LocalJoinPort}（多人游戏 → 直接连接）");
                Console.WriteLine("联机核心在后台运行，关闭本窗口不影响；结束请执行 NextLink stop。");
            }
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    // ── create ─────────────────────────────────────────────────────────────

    private static async Task<int> CreateAsync(ParsedArgs parsed)
    {
        string workDir = ResolveWorkDir(parsed);
        NextLinkConfig config = NextLinkConfig.Load(workDir);

        PclLinkMode mode = ResolveRequestedMode(parsed, config);
        if (!RequireImplemented(mode)) return 3;

        int port = parsed.GetInt("port", "端口") ?? 25565;
        if (port is < 1 or > 65535) throw new UsageException("--port 需在 1~65535 之间");

        int wait = parsed.GetInt("wait", "等待秒数") ?? 20;
        if (wait is < 5 or > 600) throw new UsageException("--wait 需在 5~600 秒之间");

        PclLinkSession.CreateOptions options = new()
        {
            Name = NormalizeCodePart(parsed.Get("name"), PclLinkCode.NameLength, "网名"),
            Secret = NormalizeCodePart(parsed.Get("secret"), PclLinkCode.SecretLength, "密钥"),
            Prefix = NormalizeCodePart(parsed.Get("prefix"), PclLinkCode.PrefixLength, "前缀", hex: true),
            OverlayIp = parsed.Get("overlay-ip") ?? config.OverlayIp,
            ServicePort = port,
            Protocol = NormalizeProtocol(parsed.Get("protocol")),
            Peers = parsed.GetAll("peer"),
            WaitSeconds = wait
        };

        using CancellationTokenSource cts = new();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            EmitStatus("正在创建大厅……");
            PclLinkSession.LinkState state;
            try
            {
                state = await PclLinkSession.CreateAsync(workDir, options, EmitStatus, cts.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                try { PclLinkSession.Stop(workDir, out _); } catch { /* 清理失败不掩盖原始异常 */ }
                throw;
            }

            JsonObject ready = new()
            {
                ["event"] = "ready",
                ["command"] = "create",
                ["mode"] = "next",
                ["inviteCode"] = state.InviteCode,
                ["network"] = state.NetworkName,
                ["host"] = state.OverlayIp,
                ["port"] = state.ServicePort,
                ["address"] = $"{state.OverlayIp}:{state.ServicePort}",
                ["listenPort"] = state.ListenPort,
                ["startedAt"] = state.StartedAt
            };
            WriteReadyFile(parsed, ready);
            if (_json)
            {
                Console.WriteLine(ready.ToJsonString(JsonOptions));
            }
            else
            {
                Console.WriteLine($"建房成功，邀请码：{state.InviteCode}");
                Console.WriteLine($"房主 overlay 地址：{state.OverlayIp}:{state.ServicePort}（加入者：NextLink join {state.InviteCode} --port {state.ServicePort}）");
                Console.WriteLine($"公共节点不通时加入者可直连本机：NextLink join {state.InviteCode} --direct <房主公网IP>:{state.ListenPort}");
                Console.WriteLine("联机核心在后台运行，结束请执行 NextLink stop。");
            }
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    // ── status / stop ──────────────────────────────────────────────────────

    private static async Task<int> StatusAsync(ParsedArgs parsed)
    {
        string workDir = ResolveWorkDir(parsed);
        PclLinkSession.LinkState? state = PclLinkSession.Load(workDir);
        if (state is null)
        {
            if (_json)
            {
                Console.WriteLine(new JsonObject { ["event"] = "status", ["running"] = false }.ToJsonString(JsonOptions));
            }
            else
            {
                Console.WriteLine("当前没有联机会话。");
            }
            return 0;
        }

        bool alive = PclLinkEasyTier.IsAlive(state.Pid);
        bool nodeAlive = alive &&
                         await PclLinkEasyTier.IsNodeAliveAsync(workDir, state.RpcPort, CancellationToken.None)
                             .ConfigureAwait(false);
        (int Remote, List<(string Ip, string Hostname, string Cost, int LatencyMs)> Peers)? peers = nodeAlive
            ? await PclLinkSession.PeersAsync(workDir, state, CancellationToken.None).ConfigureAwait(false)
            : null;
        bool running = alive && nodeAlive;

        if (_json)
        {
            JsonObject obj = new()
            {
                ["event"] = "status",
                ["running"] = running,
                ["processAlive"] = alive,
                ["nodeAlive"] = nodeAlive,
                ["mode"] = state.Mode,
                ["network"] = state.NetworkName,
                ["inviteCode"] = state.InviteCode,
                ["overlayIp"] = state.OverlayIp,
                ["servicePort"] = state.ServicePort,
                ["localJoinPort"] = state.LocalJoinPort,
                ["gatePort"] = state.GatePort,
                ["remotePeers"] = peers?.Remote,
                ["startedAt"] = state.StartedAt
            };
            if (state.LocalJoinPort > 0)
            {
                obj["address"] = $"127.0.0.1:{state.LocalJoinPort}";
                obj["host"] = "127.0.0.1";
                obj["port"] = state.LocalJoinPort;
            }
            Console.WriteLine(obj.ToJsonString(JsonOptions));
            return 0;
        }

        if (!running)
        {
            Console.WriteLine($"会话进程已退出（PID {state.Pid}），可执行 NextLink stop 清理状态后重建。");
            return 5;
        }
        Console.WriteLine($"会话运行中：{state.Mode} / {state.NetworkName}，远端节点 {peers?.Remote.ToString() ?? "?"}");
        if (state.LocalJoinPort > 0)
            Console.WriteLine($"游戏内连接地址：127.0.0.1:{state.LocalJoinPort}");
        return 0;
    }

    private static int Stop(ParsedArgs parsed)
    {
        string workDir = ResolveWorkDir(parsed);
        PclLinkSession.LinkState? state = PclLinkSession.Load(workDir);
        bool stopped = PclLinkSession.Stop(workDir, out state);
        if (state is null)
        {
            if (_json)
                Console.WriteLine(new JsonObject { ["event"] = "stop", ["stopped"] = false, ["reason"] = "no_session" }.ToJsonString(JsonOptions));
            else
                Console.WriteLine("当前没有联机会话。");
            return 0;
        }

        if (_json)
        {
            Console.WriteLine(new JsonObject
            {
                ["event"] = "stop",
                ["stopped"] = stopped,
                ["pid"] = state.Pid
            }.ToJsonString(JsonOptions));
        }
        else
        {
            Console.WriteLine(stopped ? $"已停止联机模块（PID {state.Pid}）" : $"会话进程 {state.Pid} 已不存在，只清理了状态文件");
        }
        return 0;
    }

    // ── tunnel（准入网关隧道子进程，由 PclLinkSession.StartGateTunnel 拉起）──

    private static async Task<int> TunnelAsync(ParsedArgs parsed)
    {
        string configPath = parsed.Get("config") ?? "";
        if (!File.Exists(configPath))
            throw new UsageException("tunnel 需要 --config <路径>");

        using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(configPath));
        JsonElement root = doc.RootElement;
        int localPort = root.GetProperty("localPort").GetInt32();
        string hostIp = root.GetProperty("hostIp").GetString() ?? "";
        int gatePort = root.GetProperty("gatePort").GetInt32();
        string secret = root.GetProperty("secret").GetString() ?? "";
        string ticket = root.GetProperty("ticket").GetString() ?? "";

        TextWriter? log = null;
        string logPath = parsed.Get("log") ?? "";
        if (!string.IsNullOrEmpty(logPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
            log = new StreamWriter(logPath, append: true) { AutoFlush = true };
        }

        using PclLinkGate.Client tunnel = new(localPort, hostIp, gatePort, secret, ticket, msg =>
        {
            log?.WriteLine($"[{DateTime.Now:HH:mm:ss}] {msg}");
        });
        tunnel.Start();
        EmitStatus($"网关隧道运行中：127.0.0.1:{localPort} → {hostIp}:{gatePort}");

        using CancellationTokenSource cts = new();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            await Task.Delay(Timeout.Infinite, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 正常退出
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            log?.Dispose();
        }
        return 0;
    }

    // ── 交互菜单（无参数启动时）────────────────────────────────────────────

    private static async Task<int> InteractiveAsync()
    {
        string workDir = NextLinkConfig.DefaultWorkDir;
        while (true)
        {
            NextLinkConfig config = NextLinkConfig.Load(workDir);
            PclLinkModeInfo current = PclLinkModes.Get(config.ResolveMode());
            Console.WriteLine();
            Console.WriteLine($"NextLink {AppVersion} · 独立联机应用（EasyTier {PclLinkEasyTier.Version}）");
            Console.WriteLine($"默认联机方式：{current.Name}（{current.CompletionLabel} {current.Percent}%）");
            Console.WriteLine("  1. 加入大厅");
            Console.WriteLine("  2. 创建大厅");
            Console.WriteLine("  3. 设置联机方式");
            Console.WriteLine("  4. 查看状态");
            Console.WriteLine("  5. 停止联机");
            Console.WriteLine("  0. 退出");
            Console.Write("请选择：");
            string? choice = Console.ReadLine()?.Trim();
            if (choice is null or "0" or "") return 0;
            Console.WriteLine();

            switch (choice)
            {
                case "1":
                {
                    Console.Write("邀请码：");
                    string code = (Console.ReadLine() ?? "").Trim();
                    if (code.Length == 0) break;
                    Console.Write("本地端口（直接回车 = " + config.LocalPort + "）：");
                    string portText = (Console.ReadLine() ?? "").Trim();
                    List<string> args = new() { "join", code };
                    if (int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) &&
                        port is >= 1 and <= 65535)
                        args.AddRange(new[] { "--local-port", port.ToString() });
                    await RunAsync(args.ToArray()).ConfigureAwait(false);
                    Pause();
                    break;
                }
                case "2":
                {
                    Console.Write("房主 MC 端口（直接回车 = 25565）：");
                    string portText = (Console.ReadLine() ?? "").Trim();
                    int port = 25565;
                    if (portText.Length > 0 &&
                        (!int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) ||
                         port is < 1 or > 65535))
                    {
                        Console.WriteLine("端口无效，需在 1~65535 之间。");
                        Pause();
                        break;
                    }
                    await RunAsync(new[] { "create", "--port", port.ToString(CultureInfo.InvariantCulture) })
                        .ConfigureAwait(false);
                    Pause();
                    break;
                }
                case "3":
                    Modes(new ParsedArgs());
                    Console.WriteLine();
                    Console.Write("输入要设为默认的联机方式 id（直接回车不改）：");
                    string modeId = (Console.ReadLine() ?? "").Trim();
                    if (modeId.Length > 0)
                    {
                        if (PclLinkModes.TryParse(modeId, out PclLinkMode mode))
                        {
                            NextLinkConfig updated = NextLinkConfig.Load(workDir);
                            updated.Mode = PclLinkModes.Get(mode).Id;
                            updated.Save(workDir);
                            PclLinkModeInfo info = PclLinkModes.Get(mode);
                            Console.WriteLine($"已设为默认联机方式：{info.Name}（{info.CompletionLabel} {info.Percent}%）");
                        }
                        else
                        {
                            Console.WriteLine("未知的联机方式 id。");
                        }
                    }
                    Pause();
                    break;
                case "4":
                    await RunAsync(new[] { "status" }).ConfigureAwait(false);
                    Pause();
                    break;
                case "5":
                    await RunAsync(new[] { "stop" }).ConfigureAwait(false);
                    Pause();
                    break;
                default:
                    break;
            }
        }
    }

    private static void Pause()
    {
        Console.Write("按回车返回菜单…");
        Console.ReadLine();
    }

    // ── 参数解析 ───────────────────────────────────────────────────────────

    private sealed class UsageException : Exception
    {
        public UsageException(string message) : base(message) { }
    }

    private sealed class ParsedArgs
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _multi = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _flags = new(StringComparer.OrdinalIgnoreCase);

        public List<string> Positionals { get; } = new();

        public static ParsedArgs Parse(string[] args, HashSet<string> valueOptions, HashSet<string> flagOptions)
        {
            ParsedArgs parsed = new();
            for (int i = 0; i < args.Length; i++)
            {
                string token = args[i];
                if (token.StartsWith("--", StringComparison.Ordinal))
                {
                    string key = token[2..];
                    string? inline = null;
                    int eq = key.IndexOf('=');
                    if (eq >= 0)
                    {
                        inline = key[(eq + 1)..];
                        key = key[..eq];
                    }
                    if (flagOptions.Contains(key))
                    {
                        parsed._flags.Add(key);
                        continue;
                    }
                    if (!valueOptions.Contains(key))
                        throw new UsageException($"未知选项 --{key}（NextLink help 查看可用选项）");
                    if (inline is null)
                    {
                        if (i + 1 >= args.Length)
                            throw new UsageException($"--{key} 缺少参数值");
                        inline = args[++i];
                    }
                    parsed._values[key] = inline;
                    if (!parsed._multi.TryGetValue(key, out List<string>? list))
                        parsed._multi[key] = list = new List<string>();
                    list.Add(inline);
                    continue;
                }
                parsed.Positionals.Add(token);
            }
            return parsed;
        }

        public string? Get(string key) => _values.TryGetValue(key, out string? value) ? value : null;

        public IReadOnlyList<string> GetAll(string key)
            => _multi.TryGetValue(key, out List<string>? values) ? values : Array.Empty<string>();

        public bool Flag(string key) => _flags.Contains(key);

        public int? GetInt(string key, string label)
        {
            string? raw = Get(key);
            if (raw is null) return null;
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
                throw new UsageException($"--{key} 需要整数（{label}），实际为「{raw}」");
            return value;
        }
    }
}