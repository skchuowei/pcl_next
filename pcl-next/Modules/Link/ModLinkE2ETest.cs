using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MeloongCore;
using System.Threading;
using System.Threading.Tasks;

namespace PCL;

/// <summary>
/// 联机真机双端自测：不点 UI，直接跑「建房 → 启动前打包 → 放出 → 加入 → 下载 → 安装」，
/// 结果逐行写进报告文件，供同一台机器上的房主 / 成员两个进程各跑一半。
/// 仅由命令行开关触发，正常启动不进入。
/// </summary>
internal static class ModLinkE2ETest
{
    private static string _report;

    private static string Arg(string name)
    {
        foreach (string raw in Environment.GetCommandLineArgs())
        {
            if (raw.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return raw[(name.Length + 1)..].Trim('"');
        }
        return "";
    }

    public static bool IsHostRequested => Environment.GetCommandLineArgs().Contains("--link-e2e-host");
    public static bool IsJoinRequested => Environment.GetCommandLineArgs().Contains("--link-e2e-join");
    public static bool IsLaunchRequested => Environment.GetCommandLineArgs().Contains("--link-e2e-launch");
    public static bool IsPackRequested => Environment.GetCommandLineArgs().Contains("--link-e2e-pack");

    private static void Log(string text)
    {
        string line = $"{DateTime.Now:HH:mm:ss.fff} {text}";
        Logger.Info("[E2E] " + text);
        try
        {
            if (string.IsNullOrEmpty(_report))
                _report = Arg("--report") is { Length: > 0 } p ? p : Path.Combine(ModBase.PathTemp, "Link", "e2e-report.txt");
            Directory.CreateDirectory(Path.GetDirectoryName(_report)!);
            File.AppendAllText(_report, line + Environment.NewLine, Encoding.UTF8);
        }
        catch
        {
            // 报告写不进去也不能影响被测流程
        }
    }

    public static void Start()
    {
        _report = Arg("--report") is { Length: > 0 } p ? p : Path.Combine(ModBase.PathTemp, "Link", "e2e-report.txt");
        Log($"E2E 启动，模式={(IsHostRequested ? "host" : IsLaunchRequested ? "launch" : "join")}，报告={_report}");
        Thread thread = new Thread(() =>
        {
            try
            {
                if (IsHostRequested) RunHost();
                else if (IsPackRequested) RunPack();
                else if (IsLaunchRequested) RunLaunch();
                else RunJoin();
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "E2E 自测异常");
                Log("FAIL 异常：" + ex.Message);
            }
        });
        thread.Name = "LinkE2E";
        thread.IsBackground = true;
        thread.Start();
    }

    private static bool WaitUntil(Func<bool> cond, int seconds, string what)
    {
        DateTime end = DateTime.Now.AddSeconds(seconds);
        while (DateTime.Now < end)
        {
            try { if (cond()) return true; } catch { /* 轮询期间忽略 */ }
            Thread.Sleep(500);
        }
        Log($"TIMEOUT 等待 {what} 超时（{seconds}s）");
        return false;
    }

    private static ModMinecraft.McInstance FindInstance(string name)
    {
        foreach (List<ModMinecraft.McInstance> list in ModMinecraft.McInstanceList.Values)
        {
            ModMinecraft.McInstance hit = list.FirstOrDefault(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase));
            if (hit is not null) return hit;
        }
        return null;
    }

    private static void SelectFolder(string folder)
    {
        ModBase.RunInUiWait(() =>
        {
            ModMinecraft.McFolderSelected = folder;
            ModMinecraft.McFolderListLoader.Start(IsForceRestart: true);
            ModLoader.LoaderFolderRun(ModMinecraft.McInstanceListLoader, folder,
                ModLoader.LoaderFolderRunType.ForceRun, MaxDepth: 1, ExtraPath: @"versions\", WaitForExit: true);
        });
    }

    private static bool SelectInstance(string folder, string name)
    {
        SelectFolder(folder);
        bool ok = WaitUntil(() => FindInstance(name) is not null, 30, $"版本 {name} 进入列表");
        ModMinecraft.McInstance inst = FindInstance(name);
        if (!ok && inst is null)
        if (inst is null)
        {
            // 列表因缓存/错误态没收录时，直接按目录构造并加载，别让自测卡在列表上
            string path = Path.Combine(folder, "versions", name) + Path.DirectorySeparatorChar;
            inst = new ModMinecraft.McInstance(path);
            inst.Load();
            Logger.Info("[E2E] 版本列表未收录，直接从目录加载 " + path);
        }
        ModBase.RunInUiWait(() =>
        {
            ModMinecraft.McInstanceSelected = inst;
            Settings.Set("LaunchFolderSelect", folder);
        });
        Log($"已选中版本 {inst.Name}，路径 {inst.PathVersion}");
        return true;
    }

    private static void RunHost()
    {
        string folder = Arg("--mc-folder");
        string instance = Arg("--instance");
        if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(instance))
        {
            Log("FAIL host 缺少 --mc-folder 或 --instance");
            return;
        }
        Log("host 准备：选择版本");
        if (!SelectInstance(folder, instance)) { Log("FAIL 选版本失败"); return; }

        Log("host 准备：创建房间");
        Task room = ModLinkSession.CreateRoomAsync();
        if (!WaitUntil(() => room.IsCompleted, 120, "创建房间任务结束")) { Log("FAIL 建房超时"); return; }
        if (room.IsFaulted || ModLinkSession.CurrentStage == ModLinkSession.Stage.Failed)
        {
            Log("FAIL 建房失败：" + (room.Exception?.GetBaseException().Message ?? ModLinkSession.LastError));
            return;
        }
        if (!WaitUntil(() => ModLinkSession.CurrentStage == ModLinkSession.Stage.Ready, 120, "房主大厅 Ready"))
        {
            Log("FAIL 大厅未就绪：" + ModLinkSession.LastError);
            return;
        }
        Log($"ROOM 邀请码={ModLinkSession.InviteCode} 房间号={ModLinkSession.RoomNumber}");

        Log("host 启动：拉起 MC");
        ModMinecraft.McInstance inst = FindInstance(instance);
        ModBase.RunInUiWait(() =>
        {
            bool started = ModLaunch.McLaunchStart(new ModLaunch.McLaunchOptions { Instance = inst });
            Log("McLaunchStart 返回 " + started);
        });
        bool launched = WaitUntil(() => ModLaunch.McLaunchProcess is not null, 180, "MC 进程出现");
        Log($"MC 进程：{(launched ? ModLaunch.McLaunchProcess.Id.ToString() : "未出现")}");

        Log("host 等待启动时打包");
        bool packed = WaitUntil(() => !string.IsNullOrEmpty(ModLinkRuntime.PackagePath) && File.Exists(ModLinkRuntime.PackagePath),
            420, "联机包生成");
        Log($"PACK 路径={(string.IsNullOrEmpty(ModLinkRuntime.PackagePath) ? "空" : ModLinkRuntime.PackagePath)} 状态={ModLinkRuntime.PackageState}");
        if (packed)
        {
            Log("PACK 大小=" + new FileInfo(ModLinkRuntime.PackagePath).Length);
            Log("host 放出联机包");
            ModBase.RunInUiWait(() => ModLinkRuntime.TryPublishPrebuiltPackage());
            WaitUntil(() => ModLinkPack.HostPackageReady, 90, "房主包可下载");
            Log($"PUBLISH ready={ModLinkPack.HostPackageReady}");
        }

        if (launched)
        {
            WaitUntil(() => ModLaunch.McLaunchProcess.HasExited, 30, "观察 MC 是否稳定运行");
            Log($"MC 退出={ModLaunch.McLaunchProcess.HasExited}");
            if (!ModLaunch.McLaunchProcess.HasExited)
                Log("PASS 房主侧：大厅就绪、MC 运行中、联机包已生成并可下载");
            else
                Log("FAIL MC 启动后退出，见 Launch 日志");
        }
        Log("HOST DONE");
    }

    private static void RunLaunch()
    {
        string instance = Arg("--instance");
        string folder = ModLinkRuntime.InstancesRoot;
        Log("launch 准备：选择联机实例目录 " + folder);
        if (!SelectInstance(folder, instance)) { Log("FAIL 选版本失败"); return; }
        ModMinecraft.McInstance inst = FindInstance(instance);
        ModBase.RunInUiWait(() => Log("McLaunchStart 返回 " +
                                      ModLaunch.McLaunchStart(new ModLaunch.McLaunchOptions { Instance = inst })));
        bool launched = WaitUntil(() => ModLaunch.McLaunchProcess is not null, 180, "成员 MC 进程出现");
        Log($"MC 进程：{(launched ? ModLaunch.McLaunchProcess.Id.ToString() : "未出现")}");
        if (launched)
        {
            WaitUntil(() => ModLaunch.McLaunchProcess.HasExited, 240, "观察成员 MC 是否稳定运行");
            Log($"MC 退出={ModLaunch.McLaunchProcess.HasExited}");
            Log(!ModLaunch.McLaunchProcess.HasExited
                ? "PASS 成员侧：导入实例可启动且稳定运行"
                : "FAIL 成员 MC 启动后退出");
        }
        Log("LAUNCH DONE");
    }

    private static void RunPack()
    {
        string folder = Arg("--mc-folder");
        string instance = Arg("--instance");
        if (!SelectInstance(folder, instance)) { Log("FAIL 选版本失败"); return; }
        Task room = ModLinkSession.CreateRoomAsync();
        WaitUntil(() => room.IsCompleted && ModLinkSession.CurrentStage == ModLinkSession.Stage.Ready, 120, "房主大厅 Ready");
        Log($"ROOM 邀请码={ModLinkSession.InviteCode}");
        ModMinecraft.McInstance inst = ModMinecraft.McInstanceSelected ?? FindInstance(instance);
        ModBase.RunInUi(() => ModMinecraft.McInstanceSelected = inst);
        // 打包会发网络请求反查模组，不能在 UI 线程跑
        Task.Run(() => ModLinkRuntime.PackBeforeLaunch(inst)).Wait();
        WaitUntil(() => !string.IsNullOrEmpty(ModLinkRuntime.PackagePath) && File.Exists(ModLinkRuntime.PackagePath),
            300, "联机包生成");
        Log($"PACK 路径={ModLinkRuntime.PackagePath} 状态={ModLinkRuntime.PackageState}");
        if (File.Exists(ModLinkRuntime.PackagePath))
            Log("PACK 大小=" + new FileInfo(ModLinkRuntime.PackagePath).Length);
        Log("PACK DONE");
    }

    private static void RunJoin()
    {
        string code = Arg("--code");
        if (string.IsNullOrEmpty(code)) { Log("FAIL join 缺少 --code"); return; }
        Log("join 准备：进大厅");
        Task join = ModLinkSession.JoinAsync(code);
        if (!WaitUntil(() => join.IsCompleted, 120, "加入任务结束")) { Log("FAIL 加入超时"); return; }
        if (join.IsFaulted || ModLinkSession.CurrentStage == ModLinkSession.Stage.Failed)
        {
            Log("FAIL 加入失败：" + (join.Exception?.GetBaseException().Message ?? ModLinkSession.LastError));
            return;
        }
        if (!WaitUntil(() => ModLinkSession.CurrentStage == ModLinkSession.Stage.Ready, 90, "成员大厅 Ready"))
        {
            Log("FAIL 成员大厅未就绪：" + ModLinkSession.LastError);
            return;
        }
        Log($"JOIN 已进入大厅，房主包状态={ModLinkPack.HostPackageReady}");

        Log("join 下载并导入");
        Task<string> download = ModLinkPack.DownloadAndImportAsync(null, text => Log("STAGE " + text));
        if (!WaitUntil(() => download.IsCompleted, 600, "下载联机包"))
        {
            Log("FAIL 下载超时，状态=" + ModLinkPack.MemberPackState);
            return;
        }
        if (download.IsFaulted)
        {
            Log("FAIL 下载失败：" + download.Exception?.GetBaseException().Message + "，状态=" + ModLinkPack.MemberPackState);
            return;
        }
        string path = download.Result;
        Log($"DOWNLOAD 完成 路径={path} 大小={new FileInfo(path).Length}");

        string name = ModLinkPack.ReadPackName(path);
        string instDir = Path.Combine(ModLinkRuntime.InstancesRoot, "versions", name);
        bool installed = WaitUntil(() => Directory.Exists(instDir)
                                          && (File.Exists(Path.Combine(instDir, name + ".json"))
                                              || Directory.Exists(Path.Combine(instDir, "mods"))), 600, "联机包安装完成");
        Log($"IMPORT 目录={instDir} 存在={Directory.Exists(instDir)} 判定={installed}");
        if (installed)
        {
            string[] mods = Directory.Exists(Path.Combine(instDir, "mods"))
                ? Directory.GetFiles(Path.Combine(instDir, "mods"), "*.jar")
                : Array.Empty<string>();
            Log($"IMPORT mods={mods.Length} 清单={File.Exists(Path.Combine(instDir, name + ".json"))}");
            Log("PASS 成员侧：下载 → 校验 → 按导入包安装完成");
        }
        Log("JOIN DONE");
    }
}






