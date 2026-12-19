using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;

namespace PCL.Download;

/// <summary>
/// 单个下载分块（对应 VB 的 NetThread）。
/// </summary>
internal sealed class Chunk
{
    /// <summary>区间右端尚未确定（只有首块在拿到响应头之前会处于这个状态）。</summary>
    public const long NoRangeEnd = long.MaxValue;

    public required long Start;
    public long Done;
    public required DownloadSource Source;
    public string? TempPath;

    /// <summary>
    /// 本分块**独占**的文件区间右端（闭区间）。分块创建时从「持有者区间」里切出来即固定，
    /// 此后任何新增分块都只能通过缩短持有者的区间来腾位置，不能反过来让在飞分块的区间静默缩水。
    /// <para/>旧实现没有这个账本，区间由 <c>End()</c> 取「下一个更大 Start − 1」在**查询时**反推：
    /// 后续插入分块会让在飞分块的可见区间当场缩水，但已写入的字节与 <see cref="Done"/> 不回退，
    /// 于是同一尾段在两份 .tmp 里各存一遍；合并又按 Start 顺序把 Done 个字节直接串起来，
    /// 结果文件比 FileSize 多出一整段（真机：期望 29,975,184 B，实际 30,423,278 B）。
    /// </summary>
    private long _rangeEnd = NoRangeEnd;

    public long RangeEnd => Interlocked.Read(ref _rangeEnd);

    public void SetRangeEnd(long value) => Interlocked.Exchange(ref _rangeEnd, value);

    public ChunkPhase Phase = ChunkPhase.Waiting;
    public long InitTime = Environment.TickCount64;
    public long LastReceiveTime = -1;

    /// <summary>最近一次失败的时刻（TickCount64）；0 表示从未失败。用于断点续传重试退避。</summary>
    public long FailTime;
    /// <summary>本分块累计失败次数，用于指数退避。</summary>
    public int FailCount;

    /// <summary>
    /// 已被「续传分块」接管：成功续传后置为 true，此后不再作为断点候选。
    /// <para/>修复的关键：原实现只新建续传分块、不认领旧分块，导致调度器每个周期都从同一个
    /// 断点再拉一个新分块（真机日志：起始点 1330552 每 61ms 出现一次），
    /// 同一区间被反复重新下载 —— 请求风暴打出 429，且重复字节让进度超过 100%（显示 NaN）。
    /// </summary>
    public volatile bool Superseded;

    /// <summary>本分块发起连接时所属主机（用于按主机限制并发连接数）。</summary>
    public string? HostKey;

    public bool IsEnded => Phase is ChunkPhase.Finished or ChunkPhase.Canceled;

    public long End(FileTask file)
    {
        var rangeEnd = Interlocked.Read(ref _rangeEnd);
        if (rangeEnd != NoRangeEnd) return rangeEnd;
        // 区间未登记的只有「首块还没拿到响应头」这一种：文件大小一确定就按整文件兜底，
        // 之后一旦被切割，SetRangeEnd 会把它改成真实右端。
        if (file.IsUnknownSize) return 1_000_000_000_000L;
        return file.FileSize - 1;
    }

    /// <summary>本分块区间长度；返回 -1 表示大小未知（不设上限）。</summary>
    public long RangeLength(FileTask file)
    {
        if (Interlocked.Read(ref _rangeEnd) == NoRangeEnd && file.IsUnknownSize) return -1;
        return Math.Max(0, End(file) - Start + 1);
    }

    /// <summary>
    /// 本分块对文件「唯一覆盖」的有效字节数：Done 超出本区间时按区间裁剪。
    /// <para/>进度与「数据是否已齐」都必须用这个值，不能再用累计投递字节——
    /// 重复字节会让进度虚高并提前触发合并。
    /// </summary>
    public long EffectiveDone(FileTask file)
    {
        var len = RangeLength(file);
        return len < 0 ? Done : Math.Min(Done, len);
    }

    /// <summary>未下载字节数（夹紧到 0：区间被缩短后旧分块可能已越过新右端，此时不能再写）。</summary>
    public long Undone(FileTask file) => Math.Max(0, End(file) - (Start + Done) + 1);
}

internal enum ChunkPhase
{
    Waiting,
    Connecting,
    Reading,
    Downloading,
    Finished,
    Canceled,
}

internal static class ChunkPhaseExtensions
{
    public static DownloadFileState ToFileState(this ChunkPhase phase) => phase switch
    {
        ChunkPhase.Waiting => DownloadFileState.WaitingToDownload,
        ChunkPhase.Connecting => DownloadFileState.Connecting,
        ChunkPhase.Reading => DownloadFileState.Reading,
        ChunkPhase.Downloading => DownloadFileState.Downloading,
        ChunkPhase.Finished => DownloadFileState.Finished,
        ChunkPhase.Canceled => DownloadFileState.Canceled,
        _ => DownloadFileState.WaitingToDownload,
    };
}

/// <summary>
/// 单个文件的下载任务（对应 VB 的 NetFile 状态机）。
/// </summary>
internal sealed class FileTask
{
    public const long PieceLimit = 256 * 1024;

    /// <summary>单次流读取缓冲大小。过小会因系统调用/任务切换开销限制吞吐（旧值 16KB）。</summary>
    private const int ReadBufferSize = 256 * 1024;

    /// <summary>从未送达过数据的源连续失败达到该次数即禁用（死源快速剔除）。</summary>
    private const int NeverDeliveredDisableFailCount = 5;

    public required DownloadFileRequest Request { get; init; }
    public required int Uuid { get; init; }

    public List<DownloadSource> Sources { get; } = [];
    private Queue<DownloadSource> _onceSources = new();
    private bool _retried;
    private int _firstSourceIndex;
    private int _forceRestartCount;
    /// <summary>兜底重启（ForceRestart）最大次数：超过后判定失败，避免重启-失败-重启无限循环。</summary>
    private const int MaxForceRestartAttempts = 3;

    /// <summary>
    /// 「还没拿到响应头就失败」的连续次数，跨 Reset 累计，用于文件级指数退避。
    /// <para/>为什么需要它：首包失败时 <see cref="FileSize"/> 仍是 -2，走的是整文件 Reset 重来，
    /// 分块连 FailCount 一起被清掉，于是每次重试的退避都停在 ×1，
    /// 只剩主机惩罚的固定冷却兜底 —— 429 场景下就是 3 秒 24 次请求的稳定风暴
    ///（<c>InstantFailures_AreBackedOff_NoRequestStorm</c> 守这条）。
    /// </summary>
    private int _noHeaderFails;

    /// <summary>下一次允许发起新连接的时刻（TickCount64）；文件级退避用，Reset 不清零。</summary>
    private long _nextAttemptAllowed;

    /// <summary>合并落地失败的最大重试次数（本地 I/O，与网络无关）。</summary>
    private const int MergeAttempts = 5;

    /// <summary>镜像 403 连续容忍次数：超过即视为死源（避免「一直 403」被当成限流无限重试）。</summary>
    private const int MaxMirror403Tolerated = 8;

    /// <summary>校验不通过后整文件重下的最大次数，超过即判失败（防止坏源无限重下）。</summary>
    private const int MaxVerifyRestarts = 2;
    private int _verifyFailureCount;

    /// <summary>
    /// 「只补下缺失区间」这种恢复方式的最大次数：缺口反复出现说明账本本身不可信，
    /// 再撑下去就是无限循环，直接退回整文件重下。
    /// </summary>
    private const int MaxGapSalvages = 3;
    private int _gapSalvageCount;

    /// <summary>合并入口租约：0=未进入，1=已进入。保证同一文件只会有一个合并过程。</summary>
    private int _mergeEntered;

    /// <summary>被判定「不支持 Range」但仍可用的源：单线程整文件下载时优先用它。</summary>
    private DownloadSource? _singleThreadSource;

    /// <summary>
    /// 状态为单调递进（WaitingToCheck → … → Finished/Canceled），
    /// 并发写入的最坏情况是重复推进到同一状态，因此不做加锁，仅保留 ChunksLock。
    /// </summary>
    public readonly object ChunksLock = new();
    public volatile DownloadFileState State = DownloadFileState.WaitingToCheck;

    public long FileSize = -2;
    public bool IsUnknownSize;
    public long DownloadDone;

    public List<Chunk> Chunks { get; } = [];
    private MemoryStream? _cache;

    public bool IsNoSplit => IsUnknownSize || FileSize < 1024 * 1024;

    public bool IsLocalReuse;
    public bool IsSkippedExisting;

    private int _connectCount;
    private long _connectTimeTotal;
    private int _slowRotateCount;

    public string LocalName => Path.GetFileName(Request.LocalPath);
    public FileCheckRule? Check => Request.Check;

    public static FileTask Create(DownloadFileRequest request, int uuid)
    {
        var task = new FileTask { Request = request, Uuid = uuid };
        var urls = request.Sources.Distinct().ToArray();
        for (int i = 0; i < urls.Length; i++)
            task.Sources.Add(new DownloadSource(i, urls[i].ReplaceLineEndings("").Trim()));
        return task;
    }

    public long BytesDownloaded;

    private readonly List<Exception> _errors = [];

    // ===================== 状态与源管理 =====================

    public void SetState(DownloadFileState state)
    {
        if (state > State || State == DownloadFileState.WaitingToCheck) State = state;
    }

    public bool HasAvailableSource(bool allowOnce = true)
    {
        lock (ChunksLock)
        {
            if (Sources.Any(s => !s.IsFailed)) return true;
            if (allowOnce && _onceSources.Count > 0) return true;
        }
        return false;
    }

    private DownloadSource? GetSource(int id = 0)
    {
        lock (ChunksLock)
        {
            if (Sources.Any(s => !s.IsFailed))
            {
                if (id >= Sources.Count || id < 0) id = 0;
                var current = Sources[id];
                while (current.IsFailed)
                {
                    id = (id + 1) % Sources.Count;
                    current = Sources[id];
                }
                return current;
            }
            return PeekOnceSourceInternal();
        }
    }

    /// <summary>
    /// 单线程兜底模式下取下一个可用源：跳过并移出已禁用源，队列耗尽返回 null。
    /// <para/>修复前只 Peek 队首、不剔除 <see cref="DownloadSource.IsFailed"/> 源：整体重试后
    /// 死源原样留在队首，反复对它发起 403/超时请求 → Reset → 再 Peek 同一死源，
    /// 既不换源也不 Fail，表现为永久 0 B/s 卡死（真机 NeoForge 安装卡 48% 根因）。
    /// </summary>
    private DownloadSource? PeekOnceSource()
    {
        lock (ChunksLock) return PeekOnceSourceInternal();
    }

    private DownloadSource? PeekOnceSourceInternal()
    {
        while (_onceSources.Count > 0)
        {
            var candidate = _onceSources.Peek();
            if (!candidate.IsFailed) return candidate;
            _onceSources.Dequeue();
        }
        return null;
    }

    /// <summary>
    /// 为「追加分块」挑选下载源。
    /// <para/>多源并行（默认开启）：在未禁用且允许分段的源里按「慢源降级 → 活动分块少 →
    /// 实测吞吐高 → 首包竞速胜负」排序，让官方 CDN 与镜像同时分担同一文件的分块；
    /// 参与源数受 <see cref="DownloadOptions.MultiSourceMaxSources"/> 约束。
    /// 关闭多源并行时退回旧行为：竞速已分胜负且文件 ≤32MB 的场合只允许赢家参与。
    /// </para>
    /// </summary>
    private DownloadSource? GetSplitCapableSource(DownloadOptions options)
    {
        lock (ChunksLock)
        {
            var candidates = Sources
                .Where(s => !s.IsFailed && !s.RangeUnsupported &&
                            !options.NoSplitHostKeywords.Any(k => s.Url.Contains(k, StringComparison.OrdinalIgnoreCase)))
                .ToList();
            if (candidates.Count == 0) return null;

            // 公益镜像（BMCLAPI）不参与追加分块（2026-12-19，代码级关多线程）：
            // 每文件只允许一条连接，已在跑的那条把整个文件拉完即可；切分块等于给对方加压。
            // 因此这里直接把它从追加分块池里摘掉——全都摘空就返回 null，不再开新分块。
            candidates = candidates.Where(s => !IsSingleConnectionHost(s, options)).ToList();
            if (candidates.Count == 0) return null;

            // 小文件（≤32MB）粘住首包竞速赢家（2026-12-19）：
            // 这类文件本身只需几秒，多源并行省不下多少时间，却会把分块摊给竞速落败的源。
            // 真机 Forge 安装器（8.8MB，镜像 4.5MB/s、官方 maven 只有 16KB/s 的滴流）：
            // 12 条分块里 8 条压在官方源上，整段 0～36KB/s 抖动 2 分钟；只让赢家独占 2 秒即可下完。
            // 大文件（>32MB）才值得多源分担，那里单源吞吐确实是瓶颈。
            if (FileSize is > 0 and <= 32L * 1024 * 1024 && Sources.Any(s => s.HedgeWins > 0))
            {
                candidates = candidates.Where(s => s.HedgeWins > 0).ToList();
                if (candidates.Count == 0) return null;
            }

            if (!options.MultiSourceParallel)
            {
                // 旧行为：只允许首包竞速赢家参与追加分块。
                // 未参赛的源速度未知、落败的源已知更慢，把追加分块压上去只会吃满一个连接超时
                //（真机 NeoForge installer：竞速赢家是不允许分段的镜像，2 个追加分块却压到
                // 6s 超时的官方 maven，7MB 拖了近 10 秒）。
                if (FileSize is > 0 and <= 32L * 1024 * 1024 && Sources.Any(s => s.HedgeWins > 0))
                {
                    candidates = candidates.Where(s => s.HedgeWins > 0).ToList();
                    if (candidates.Count == 0) return null;
                }
                return candidates
                    .OrderByDescending(s => s.HedgeWins)
                    .ThenBy(s => s.HedgeLosses)
                    .ThenBy(s => Chunks.Count(c => ReferenceEquals(c.Source, s) && !c.IsEnded))
                    .ThenBy(s => s.Id)
                    .First();
            }

            // 只把「已经证明能出数据」的源拉进并行池（2026-12-19）：
            // 从未送达任何字节、也没赢过首包竞速的源，多半是被墙 / 建连后不发数据的死连接。
            // 把追加分块压上去只能白等一个连接超时，真机表现为整个下载阶段 0 B/s 卡几分钟
            // （Forge 安装器：官方 maven 在国内不可达，分块被摊过去后一次就要等 15 秒）。
            // 仍保留它们做兜底：当没有任何源证明过自己时，下面的流程照旧会把分块派给它们。
            if (candidates.Any(s => s.HedgeWins > 0 || s.SpeedSampleBytes > 0))
                candidates = candidates.Where(s => s.HedgeWins > 0 || s.SpeedSampleBytes > 0).ToList();
            if (candidates.Count == 0) return null;

            // 多源并行：参与源数有限，名额已满时只在已参与的源里继续挑。
            // 否则每轮追加大概率挑到新源，分块被摊给 5、6 个源各一两条连接，反而整体变慢。
            var participating = new List<DownloadSource>();
            foreach (var c in Chunks)
            {
                if (c.IsEnded || c.Source.IsFailed) continue;
                if (!participating.Contains(c.Source)) participating.Add(c.Source);
            }
            var maxSources = options.MultiSourceMaxSources > 0 ? options.MultiSourceMaxSources : int.MaxValue;
            if (participating.Count >= maxSources)
            {
                var allowed = candidates.Where(s => participating.Contains(s)).ToList();
                candidates = allowed.Count > 0 ? allowed : participating.Where(s => !s.IsFailed).ToList();
                if (candidates.Count == 0) return null;
            }

            // 一次性取齐速度样本（避免排序 lambda 里反复加锁）
            var stats = candidates.Select(s =>
            {
                double speed;
                long samples;
                lock (s.SpeedLock)
                {
                    speed = s.SpeedEwma;
                    samples = s.SpeedSampleBytes;
                }
                var isSlow = options.MultiSourceSlowSourceBytesPerSecond > 0 &&
                             speed >= 0 && samples >= 1024 * 1024 &&
                             speed < options.MultiSourceSlowSourceBytesPerSecond;
                return new
                {
                    Source = s,
                    Slow = isSlow ? 1 : 0,
                    Active = Chunks.Count(c => ReferenceEquals(c.Source, s) && !c.IsEnded),
                    Speed = speed,
                };
            }).ToList();

            return stats
                .OrderBy(x => x.Slow)               // 有可信证据的慢源排到最后
                .ThenBy(x => x.Active)              // 先把连接铺到还闲着的源上
                .ThenByDescending(x => x.Speed)     // 同负载时快源优先（未知速度 -1 不奖不罚）
                .ThenByDescending(x => x.Source.HedgeWins)
                .ThenBy(x => x.Source.HedgeLosses)
                .ThenBy(x => x.Source.Id)
                .Select(x => x.Source)
                .First();
        }
    }

    /// <summary>
    /// 用刚结束的分块更新源吞吐样本（多源并行的选源依据）。
    /// <para/>门槛：至少 256 KB 且耗时 ≥1 秒 —— 太小的分块受建连/首包开销主导，
    /// 会把一个健康的快源误判成慢源，此后所有新分块都被排到它后面。
    /// 样本只影响优先级，不参与判死。
    /// </para>
    /// </summary>
    private void UpdateSourceSpeed(Chunk chunk)
    {
        var elapsed = Environment.TickCount64 - chunk.InitTime;
        var done = chunk.Done;
        if (done < 256 * 1024 || elapsed < 1000) return;
        var speed = done * 1000.0 / elapsed;
        var source = chunk.Source;
        lock (source.SpeedLock)
        {
            source.SpeedEwma = source.SpeedEwma < 0 ? speed : source.SpeedEwma * 0.7 + speed * 0.3;
            source.SpeedSampleBytes += done;
        }
    }

    /// <summary>
    /// 慢速下载源判定：分块持续传输超过阈值时间但平均速度仍低于阈值，且存在其他可用源时，
    /// 建议保留断点换源续传（不记失败、不禁用源）。避免“还活着但极慢”的源把文件拖成龟速。
    /// </summary>
    private bool ShouldRotateSlowSource(Chunk chunk, DownloadOptions options, long firstDataTime)
    {
        if (options.SlowSourceRotateSpeedBytesPerSecond <= 0) return false;
        if (IsUnknownSize || FileSize <= 0) return false; // 仅支持已知大小的文件（Range 续传依赖确定的区间）
        if (chunk.Source.SingleChunk is not null) return false;
        if (Volatile.Read(ref _slowRotateCount) >= Math.Max(2, Sources.Count * 2)) return false; // 防止各源都慢时反复重连
        var elapsed = Environment.TickCount64 - firstDataTime;
        if (elapsed < options.SlowSourceRotateAfterMilliseconds) return false;
        var average = chunk.Done * 1000.0 / elapsed;
        if (average >= options.SlowSourceRotateSpeedBytesPerSecond) return false;
        lock (ChunksLock)
        {
            return Sources.Any(s => !s.IsFailed && !ReferenceEquals(s, chunk.Source));
        }
    }

    private int ConnectAverage => _connectCount == 0 ? -1 : (int)(_connectTimeTotal / _connectCount);

    public double Progress
    {
        get
        {
            switch (State)
            {
                case DownloadFileState.WaitingToCheck:
                    return 0;
                case DownloadFileState.WaitingToDownload:
                    return 0.01;
                case DownloadFileState.Connecting:
                    return 0.02;
                case DownloadFileState.Reading:
                    return 0.04;
                case DownloadFileState.Downloading:
                {
                    // 未知大小 / 大小尚未知时用 0.5 占位；并夹紧到 [0,1]，
                    // 否则 1 - original 为负时 Math.Pow 会算出 NaN（进度条显示 NaN%）
                    var original = IsUnknownSize || FileSize <= 0 ? 0.5 : DownloadDone / (double)FileSize;
                    if (double.IsNaN(original) || double.IsInfinity(original)) original = 0.5;
                    original = Math.Clamp(original, 0, 1);
                    original = 1 - Math.Pow(1 - original, 0.9);
                    return original * 0.93 + 0.05;
                }
                case DownloadFileState.Merging:
                    return 0.99;
                default:
                    return 1;
            }
        }
    }

    /// <summary>
    /// 数据是否已齐（可以进入合并）。只看「唯一覆盖的字节」，不再看是谁触发的：
    /// 末块因换源/失败退场时同样可能已经把 FileSize 顶满，此时若跳过合并，这个文件就再没人推进。
    /// <para/>必须用 <see cref="Chunk.EffectiveDone"/> 求和而不是累计投递字节 <see cref="DownloadDone"/>：
    /// 后者把「切给别人、自己又重复写过的尾段」也计进去，会让进度虚高到 FileSize 并提前合并，
    /// 合出来的是重复字节（真机 30,423,278 B vs 29,975,184 B 的直接成因）。
    /// </summary>
    public bool IsDataComplete
    {
        get
        {
            if (IsUnknownSize) return Interlocked.Read(ref DownloadDone) > 0;
            if (FileSize < 0) return false;
            lock (ChunksLock)
            {
                long covered = 0;
                foreach (var chunk in Chunks) covered += chunk.EffectiveDone(this);
                return covered >= FileSize;
            }
        }
    }

    /// <summary>
    /// 是否仍有分块处于「持有临时文件写入」的阶段（建连/读取/下载）。
    /// <para/>合并读分块的 .tmp 时必须以 FileShare.None 之外的前提打开，否则与写入方直接冲突。
    /// </summary>
    public bool HasActiveWriter
    {
        get
        {
            lock (ChunksLock)
            {
                return Chunks.Any(c => c.Phase is ChunkPhase.Connecting or ChunkPhase.Reading or ChunkPhase.Downloading);
            }
        }
    }

    // ===================== 分块调度 =====================

    /// <summary>
    /// 是否存在失败中断、仍留有未下载区间需要断点续传的分块。
    /// 断点续传属恢复而非追加并发，调度时不受速度门限制。
    /// 处于失败退避冷却中的分块不计入，避免「失败即重拉」形成请求风暴（429 限速后全线 0 B/s）。
    /// </summary>
    public bool HasBrokenChunk(DownloadOptions options)
    {
        lock (ChunksLock)
        {
            foreach (var c in Chunks)
                if (IsBrokenReady(c, options)) return true;
        }
        return false;
    }

    /// <summary>
    /// 分块是否处于「失败中断、留有未下载区间、且已过重试冷却」的可续传状态。
    /// </summary>
    private bool IsBrokenReady(Chunk c, DownloadOptions options)
    {
        // 已被续传分块接管的旧分块不再重复认领（否则同一断点每个调度周期都会被重新拉一次）
        if (c.Superseded) return false;
        if (c.Phase != ChunkPhase.Canceled || c.Undone(this) <= 0) return false;
        if (c.FailTime > 0 && options.RetryBackoffMilliseconds > 0)
        {
            // 指数退避：×1 / ×2 / ×4 / ×8 封顶
            var backoff = Math.Min(8, 1 << Math.Min(Math.Max(c.FailCount - 1, 0), 3));
            if (Environment.TickCount64 - c.FailTime < (long)options.RetryBackoffMilliseconds * backoff) return false;
        }
        return true;
    }

    /// <summary>
    /// 尝试开启一个新的下载分块。返回 null 表示当前不应开启。
    /// 状态推进不加锁（见 State 字段说明），分块操作统一由 ChunksLock 保护。
    /// </summary>
    public Chunk? TryBeginChunk(DownloadOptions options, int runningChunks)
    {
        try
        {
            if (State >= DownloadFileState.Merging || State == DownloadFileState.WaitingToCheck) return null;
            if (Environment.TickCount64 < Interlocked.Read(ref _nextAttemptAllowed)) return null;
            if (State < DownloadFileState.Connecting) State = DownloadFileState.Connecting;

            long start;
            long rangeEnd = Chunk.NoRangeEnd;
            DownloadSource? source;
            var isSingleThreadOnce = false;
            var inheritedFailCount = 0;
            Chunk? claimedBroken = null;
            Chunk? splitOwner = null;
            int? advanceFirstSourceTo = null;

            lock (ChunksLock)
            {
                // 单文件并发上限：防止一个大文件吃满主机名额，把小文件挤成串行
                var perFileLimit = options.MaxChunksPerFile > 0
                    ? Math.Min(options.MaxConcurrentChunks, options.MaxChunksPerFile)
                    : options.MaxConcurrentChunks;
                if (runningChunks >= perFileLimit || !HasAvailableSource()) return null;

                if (IsNoSplit && Chunks.Any(c => !c.IsEnded))
                {
                    return null;
                }
                if (!HasAvailableSource(allowOnce: false))
                {
                    // 只剩单线程源：整文件单线程下载。
                    // 注意：这里**不能**写成「没有可分段源就走单线程」——NoSplitHostKeywords 命中的源
                    // 依然支持 Range 断点续传，强行整文件重下会让「突发后停滞」的文件永远重头开始。
                    var onceSource = _singleThreadSource is { IsFailed: false }
                        ? _singleThreadSource
                        : PeekOnceSource();
                    if (onceSource is not null && onceSource.SingleChunk is Chunk alive && !alive.IsEnded) return null;
                    // 单线程整文件下载必须独占本轮：先等在跑的分块收尾，再清掉历史分块与临时文件。
                    // 否则多轮「起始点 0」的分块会一起进合并，拼出双倍大小的坏文件
                    //（真机 NeoForge installer 拼成 15.6MB、ZipFile 报 End of Central Directory 缺失）。
                    if (Chunks.Any(c => !c.IsEnded)) return null;
                    if (Chunks.Count > 0) Reset(options);
                    isSingleThreadOnce = true;
                    start = 0;
                    // 大小已知时区间右端就是文件末尾；未知（-2/-1）留空，等响应头回来再登记。
                    rangeEnd = !IsUnknownSize && FileSize >= 0 ? FileSize - 1 : Chunk.NoRangeEnd;
                    source = onceSource ?? GetSource(0);
                    if (source is null)
                    {
                        // once 队列耗尽且无未禁用多线程源：不能再空转，直接判定失败。
                        var lastError = Sources.Select(s => s.Error).FirstOrDefault(e => e is not null);
                        Fail(lastError ?? new Exception("所有下载源均不可用：" + LocalName));
                        return null;
                    }
                }
                else
                {
                    // 首个分块
                    if (Chunks.Count == 0)
                    {
                        start = 0;
                        rangeEnd = !IsUnknownSize && FileSize >= 0 ? FileSize - 1 : Chunk.NoRangeEnd;
                        source = GetSource(_firstSourceIndex);
                        if (source is null) return null;
                        // 与「认领断点」同理：轮转下标必须等分块真正建出来再前进。
                        // 否则被限频/主机并发拒绝的那一轮也会把下标推走（例如本应先用首选慢源，
                        // 结果一次预约失败后直接跳到第二个源），首选源被静默跳过。
                        advanceFirstSourceTo = source.Id + 1;
                    }
                    else
                    {
                        // 接续失败点（仅认领已过退避冷却的分块，避免失败即重拉的请求风暴）
                        Chunk? broken = null;
                        foreach (var c in Chunks.OrderBy(c => c.Start))
                        {
                            if (IsBrokenReady(c, options))
                            {
                                broken = c;
                                break;
                            }
                        }
                        if (broken is not null)
                        {
                            // 区间交接：续传块接管的是「旧块区间里还没下载的那一段」，
                            // 旧块的右端必须同步缩到交接点之前 —— 否则同一尾段会被两个分块各写一遍。
                            var brokenEnd = broken.End(this);
                            var brokenLen = broken.RangeLength(this);
                            // 旧账本时代 Done 可能已越过可见区间：先按区间裁剪，否则续传点会落到区间外
                            var covered = brokenLen < 0 ? broken.Done : Math.Min(broken.Done, brokenLen);
                            if (brokenLen >= 0 && covered >= brokenLen)
                            {
                                // 这个区间其实已经下满了，只是状态没落成 Finished（换源/失败打断）：
                                // 认领它毫无意义，直接作废，让「覆盖已满」把文件推进到合并。
                                broken.Superseded = true;
                                return null;
                            }
                            start = broken.Start + covered;
                            rangeEnd = brokenEnd;
                            // 续传选源（2026-12-19）：小文件已定胜负时必须回到赢家。
                            // 原来固定取「旧源的下一个源」，一遇限流/超时就跳到竞速落败的慢源，
                            // 真机 Forge 安装器每跳一次就要白等一个连接超时。
                            source = FileSize is > 0 and <= 32L * 1024 * 1024
                                ? GetHedgeWinner() ?? GetSource(broken.Source.Id + 1)
                                : GetSource(broken.Source.Id + 1);
                            if (source is null) return null;
                            // 认领动作必须等分块真正创建后才生效：中间还有限频/主机并发等可能提前返回 null，
                            // 若先标记「已被认领」再返回，这一区间就永远没有分块负责（实测卡在 66% 不动）
                            claimedBroken = broken;
                            // 继承失败次数：同一点反复失败时指数退避要跨分块生效，
                            // 否则每次重拉都是新分块（FailCount 归零），退避永远停在 ×1。
                            // 上次尝试有实际进展时退一档，避免偶发抖动过度惩罚
                            inheritedFailCount = broken.Done > 0 ? Math.Max(0, broken.FailCount - 1) : broken.FailCount;
                        }
                        else
                        {
                            // 追加线程：切割最大碎片
                            // 选源改为「负载均衡 + 允许分段」：多源时把新分块摊到活动分块更少的源上，
                            // 并跳过禁止分段的主机（如 BMCLAPI），让其余源也可参与并行下载
                            //
                            // 但要等首个分块真的吐出字节再开追加分块：首包竞速还没有结果时开出来的分块
                            // 只能盲选源，多半压到随后被判慢的源上，白白吃满一个连接超时
                            //（真机 NeoForge installer：2 个追加分块压到 6s 超时的官方源，7MB 拖了 8 秒多）。
                            // 首包一到，竞速胜负已定，`GetSplitCapableSource` 就能避开竞速落败的慢源。
                            if (!Chunks.Any(c => c.Done > 0)) return null;
                            source = GetSplitCapableSource(options);
                            if (source is null) return null;
                            Chunk? largest = null;
                            long largestUndone = 0;
                            foreach (var c in Chunks)
                            {
                                var undone = c.Undone(this);
                                if (largest is null || undone > largestUndone)
                                {
                                    largest = c;
                                    largestUndone = undone;
                                }
                            }
                            if (largest is null || largestUndone < options.PieceLimitBytes) return null;
                            var largestEnd = largest.End(this);
                            // 从「未下载尾部」的 60% 处下刀：新块只拿它真正没写过的区间，
                            // 旧块右端立即缩到 start - 1，此后旧块的写循环因 Undone()==0 自行停手。
                            start = largestEnd - (long)(largestUndone * 0.4);
                            if (start <= largest.Start || start > largestEnd) return null;
                            rangeEnd = largestEnd;
                            splitOwner = largest;
                        }
                    }
                }

                if (start < 0 || (start > FileSize && FileSize >= 0 && !IsUnknownSize)) return null;
                // 区间自检：起点必须落在自己的区间内，绝不允许「起点在右端之后」的空区间分块
                if (rangeEnd != Chunk.NoRangeEnd && start > rangeEnd) return null;

                // 公益镜像（BMCLAPI）每文件只允许一条连接（2026-12-19，代码级关多线程）：
                // 无论是首块、追加分块还是断点续传，都在这里统一把关。对方是免费公益服务，
                // 单文件十几条连接只会换来 429；实测单连接就有 4.5～8 MB/s，分块没有收益。
                // 已在跑的那条连接不动（断了会走续传），只是不再为同一文件开第二条。
                if (IsSingleConnectionHost(source, options) &&
                    Chunks.Any(c => !c.IsEnded && !c.Superseded && !ReferenceEquals(c, claimedBroken) &&
                                    ReferenceEquals(c.Source, source)))
                    return null;

                // 连接发起限频（非阻塞）：未到间隔则本轮放弃，下个调度周期再试
                if (!HostStartThrottle.TryReserve(source.Url, options)) return null;

                // 按主机限制并发分块数：受限镜像（BMCLAPI 等）开太多连接会被限速（429），
                // 官方 CDN 则放宽到 MaxChunksPerHostUnrestricted 以吃满带宽。
                var hostKey = HostConcurrency.KeyOf(source.Url);
                var hostLimit = options.HostConcurrencyLimitedKeywords.Any(k =>
                        source.Url.Contains(k, StringComparison.OrdinalIgnoreCase))
                    ? options.MaxChunksPerHost
                    : options.MaxChunksPerHostUnrestricted;
                if (!HostConcurrency.TryEnter(hostKey, hostLimit)) return null;

                var chunk = new Chunk
                {
                    Start = start,
                    Source = source,
                    HostKey = hostKey,
                    FailCount = inheritedFailCount,
                };
                chunk.SetRangeEnd(rangeEnd);
                if (isSingleThreadOnce)
                {
                    source.SingleChunk = chunk;
                }
                // 分块真正落地后才认领旧断点：中间任何提前返回都不会把区间变成无人负责的孤儿
                if (claimedBroken is not null)
                {
                    // 区间交接：旧块只保留「自己已经下完的那一段」，其余全部划给新块。
                    // Done=0 时旧块区间长度归零（合并时自动跳过），同起点重复也不再被双计。
                    claimedBroken.SetRangeEnd(start - 1);
                    claimedBroken.Superseded = true;
                    chunk.FailCount = inheritedFailCount;
                }
                // 切割同理：持有者区间缩到新块起点之前，账本上两段严格不重叠
                if (splitOwner is not null) splitOwner.SetRangeEnd(start - 1);
                Chunks.Add(chunk);
                if (advanceFirstSourceTo is { } nextFirst) _firstSourceIndex = nextFirst;
                // 与 VB 对齐：首分块记 Info，续传/追加分块记日志留痕（此前完全静默，UI 卡死时无从排查）
                options.Log?.Invoke(start == 0
                    ? $"{LocalName}：开始下载，起始点 0，{source.Url}"
                    : $"{LocalName}：开始分块，起始点 {start}，{source.Url}");
                return chunk;
            }
        }
        catch (Exception ex)
        {
            Fail(new Exception($"尝试开始下载分块失败（{LocalName}）", ex));
            return null;
        }
    }

    // ===================== 首包对冲 =====================

    /// <summary>
    /// 一次「建立连接 → 校验响应 → 读到首包」的尝试。
    /// <para/>首包对冲时会有两个 attempt 并行，先完成者胜出并接管其连接，另一个立即释放。
    /// </summary>
    private sealed class ChunkAttempt
    {
        public required DownloadSource Source;
        public HttpRequestMessage? Request;
        public HttpResponseMessage? Response;
        public Stream? Stream;
        public CancellationTokenSource Cts = null!;
        public byte[] Buffer = new byte[ReadBufferSize];
        public int FirstCount;
        public long ContentLength;
        public long ElapsedMilliseconds;
        private int _disposed;
        private bool _detached;

        /// <summary>把连接所有权交给调用方（由 RunChunkAsync 的 finally 释放），之后 Dispose 不再动连接。</summary>
        public void Detach()
        {
            _detached = true;
            Request = null;
            Response = null;
            Stream = null;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            // 胜出的连接已移交，不能取消（取消会中断主流程正在读的流）
            if (!_detached)
            {
                try { Cts.Cancel(); } catch { /* 已释放 */ }
            }
            try { Stream?.Dispose(); } catch { /* 忽略 */ }
            try { Response?.Dispose(); } catch { /* 忽略 */ }
            try { Request?.Dispose(); } catch { /* 忽略 */ }
            try { Cts.Dispose(); } catch { /* 忽略 */ }
        }
    }

    /// <summary>
    /// 建立连接、校验响应、读取首包。整个过程可被对冲：两个源同时跑，先拿到首包者胜。
    /// </summary>
    private async Task<ChunkAttempt> OpenAttemptAsync(
        Chunk chunk, DownloadSource source, DownloadOptions options, EngineContext ctx,
        int timeout, bool firstThread, CancellationToken cancellationToken)
    {
        var attempt = new ChunkAttempt { Source = source };
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attempt.Cts = cts;
        var startedAt = Environment.TickCount64;
        try
        {
            cts.CancelAfter(timeout);

            attempt.Request = new HttpRequestMessage(HttpMethod.Get, source.Url);
            ApplyBrowserHeaders(attempt.Request, Request, source.Url);
            if (!firstThread) attempt.Request.Headers.Range = new RangeHeaderValue(chunk.Start, null);

            attempt.Response = await ctx.Client.SendAsync(
                    attempt.Request, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                // 与读超时同理：建连挂死时代理/网络层不会及时响应令牌取消，
                // 用 WaitAsync 保证到点即返回，随后 attempt.Dispose() 取消并关闭连接
                .WaitAsync(TimeSpan.FromMilliseconds(Math.Max(1, timeout)), cancellationToken)
                .ConfigureAwait(false);
            if (!attempt.Response.IsSuccessStatusCode)
                throw new HttpStatusCodeException(
                    $"错误码 {(int)attempt.Response.StatusCode}，{source.Url}", (int)attempt.Response.StatusCode);
            if (State == DownloadFileState.Canceled) throw new OperationCanceledException(cancellationToken);

            attempt.ContentLength = attempt.Response.Content.Headers.ContentLength ?? -1;
            ValidateAttemptResponse(attempt, chunk, source, firstThread, options);

            attempt.Stream = await attempt.Response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            // 首包读取挂上 attempt 自己的令牌：竞速落败时 Dispose 里的 Cancel 能立刻断开连接，
            // 否则落败的源要挂满一个停滞超时周期（10s）才释放，白白占着连接与并发名额
            attempt.FirstCount = await ctx.ReadWithTimeout(
                attempt.Stream, attempt.Buffer, options.ReadStallTimeoutMilliseconds, cts.Token).ConfigureAwait(false);
            attempt.ElapsedMilliseconds = Environment.TickCount64 - startedAt;
            return attempt;
        }
        catch
        {
            attempt.Dispose();
            throw;
        }
    }

    private int _sizeLogged;

    /// <summary>响应校验（文件大小、Range 支持、大小一致性）。与顺序下载路径的语义完全一致。</summary>
    private void ValidateAttemptResponse(
        ChunkAttempt attempt, Chunk chunk, DownloadSource source, bool firstThread, DownloadOptions options)
    {
        var contentLength = attempt.ContentLength;
        bool rangeNotSupported = false;
        if (contentLength < 0)
        {
            if (FileSize > 1)
            {
                if (chunk.Start == 0)
                    options.Log?.Invoke($"{LocalName}：文件大小未知，但已从其他下载源获取，不作处理");
                else
                    rangeNotSupported = true;
            }
            else
            {
                FileSize = -1;
                IsUnknownSize = true;
                if (Interlocked.Exchange(ref _sizeLogged, 1) == 0)
                    options.Log?.Invoke($"{LocalName}：文件大小未知");
            }
        }
        else if (firstThread)
        {
            var check = Check;
            if (check is not null)
            {
                if (check.MinSize > 0 && contentLength < check.MinSize)
                    throw new Exception($"文件大小不足，获取结果为 {contentLength}，要求至少为 {check.MinSize}。");
                if (check.ActualSize > 0 && contentLength != check.ActualSize)
                    throw new Exception($"文件大小不一致，获取结果为 {contentLength}，要求必须为 {check.ActualSize}。");
            }
            FileSize = contentLength;
            IsUnknownSize = false;
            // 已拿到响应头：文件级退避计数清零，恢复正常调度节奏
            Interlocked.Exchange(ref _noHeaderFails, 0);
            Interlocked.Exchange(ref _nextAttemptAllowed, 0);
            // 对冲时两个 attempt 会同时走到这里，日志只打一次
            if (Interlocked.Exchange(ref _sizeLogged, 1) == 0)
                options.Log?.Invoke($"{LocalName}：文件大小 {contentLength}");
            if (contentLength > 50L * 1024 * 1024) CheckDiskSpace(contentLength, options);
        }
        else if (FileSize < 0)
        {
            throw new Exception("非首分块运行时，尚未获取文件大小");
        }
        else if (chunk.Start > 0 && contentLength >= FileSize)
        {
            rangeNotSupported = true;
        }
        else if (contentLength != FileSize - chunk.Start)
        {
            throw new RangeNotSupportedException(
                $"获取到的分段大小不一致：Range 起始于 {chunk.Start}，预期 {FileSize - chunk.Start}，返回 {contentLength}，总大小 {FileSize}");
        }
        if (rangeNotSupported)
        {
            lock (ChunksLock)
            {
                if (source.SingleChunk == chunk) rangeNotSupported = false; // 单线程源不因 Range 被禁用
            }
            if (rangeNotSupported)
                throw new RangeNotSupportedException(
                    $"该下载源不支持分段下载：Range 起始于 {chunk.Start}，预期 ContentLength 为 {FileSize - chunk.Start}，返回 ContentLength 为 {contentLength}，总文件大小 {FileSize}");
        }
    }

    /// <summary>
    /// 取当前文件的首包竞速赢家（2026-12-19）：小文件用它独占连接。
    /// <para/>没有赢家（首个分块还没跑完竞速）时返回 null，调用方按老规则选源。
    /// </summary>
    private DownloadSource? GetHedgeWinner()
    {
        lock (ChunksLock)
        {
            return Sources
                .Where(s => !s.IsFailed && s.HedgeWins > 0)
                .OrderByDescending(s => Interlocked.Read(ref s.DeliveredBytes) > 0)
                .ThenBy(s => s.Id)
                .FirstOrDefault();
        }
    }

    /// <summary>
    /// 是否对本次分块启用首包对冲（2026-12-19 扩展）。
    /// <para/>首块：至少两个可用源即对冲，用来快速选出真正的赢家。
    /// <para/>非首块：只有当「本块的主源从未送出过任何字节、而另一个源已经证明能出数据」时才对冲。
    /// 这类主源基本是被墙 / 建连后不发数据的死连接，不对冲就要白等一个连接超时；
    /// 真机 Forge 安装器（镜像 4.5 MB/s、官方 maven 不可达）整段卡 2 分钟 0 B/s 即此。
    /// </summary>
    private bool ShouldHedge(DownloadOptions options, bool firstThread, DownloadSource primary)
    {
        if (options.HedgeDelayMilliseconds <= 0) return false;
        lock (ChunksLock)
        {
            if (Sources.Count(s => !s.IsFailed) < 2) return false;
        }
        if (firstThread) return true;
        if (Interlocked.Read(ref primary.DeliveredBytes) > 0) return false;
        return Sources.Any(s => !s.IsFailed && !ReferenceEquals(s, primary) &&
                                Interlocked.Read(ref s.DeliveredBytes) > 0);
    }

    /// <summary>
    /// 挑选对冲的第二个源：优先历史上赢过竞速、少输的源，其次优先已经送出过数据的源
    /// （2026-12-19：避免挑到另一个同样没出过数据的死源，白开一条连接）。
    /// <para/>公益镜像（BMCLAPI）若已为本文件开着连接，则不再选它做对冲：对方每文件只该有一条连接。
    /// </summary>
    private DownloadSource? PickHedgeCandidate(DownloadSource primary, DownloadOptions options)
    {
        lock (ChunksLock)
        {
            return Sources
                .Where(s => !s.IsFailed && !ReferenceEquals(s, primary))
                .Where(s => !IsSingleConnectionHost(s, options) ||
                            !Chunks.Any(c => !c.IsEnded && !c.Superseded && ReferenceEquals(c.Source, s)))
                .OrderByDescending(s => Interlocked.Read(ref s.DeliveredBytes) > 0)
                .ThenByDescending(s => s.HedgeWins)
                .ThenBy(s => s.HedgeLosses)
                .ThenBy(s => s.Id)
                .FirstOrDefault();
        }
    }

    /// <summary>
    /// 是否为「每文件只允许一条连接」的公益镜像主机（默认 BMCLAPI，见
    /// <see cref="DownloadOptions.SingleConnectionHostKeywords"/>）。
    /// <para/>这类源仍可正常下载，只是不走分块并行：免费公益服务扛不住单文件十几条连接，
    /// 实测单连接就有 4.5～8 MB/s，多线程只会换来 429。
    /// </summary>
    private static bool IsSingleConnectionHost(DownloadSource source, DownloadOptions options)
    {
        var keys = options.SingleConnectionHostKeywords;
        if (keys is null || keys.Count == 0) return false;
        return keys.Any(k => !string.IsNullOrEmpty(k) &&
                             source.Url.Contains(k, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 首包对冲：主源先跑，超过 <see cref="DownloadOptions.HedgeDelayMilliseconds"/> 仍无数据时，
    /// 立即向另一个可用源发起同一区间请求，谁先吐出首包谁继续下载，另一个连接立刻断开。
    /// <para/>典型收益：官方源能建连却不发数据时，从「干等 30 秒超时再换源」缩短到约 1 秒。
    /// </summary>
    private async Task<ChunkAttempt> OpenWithHedgeAsync(
        Chunk chunk, DownloadSource primary, DownloadOptions options, EngineContext ctx,
        int timeout, bool firstThread, CancellationToken cancellationToken)
    {
        var primaryTask = OpenAttemptAsync(chunk, primary, options, ctx, timeout, firstThread, cancellationToken);
        var hedgeDelay = options.HedgeDelayMilliseconds;

        var finished = await Task.WhenAny(primaryTask, Task.Delay(hedgeDelay, cancellationToken)).ConfigureAwait(false);
        if (finished == primaryTask)
        {
            var attempt = await primaryTask.ConfigureAwait(false); // 失败则交给上层既有失败流程处理
            Interlocked.Increment(ref attempt.Source.HedgeWins);
            return attempt;
        }

        var secondary = PickHedgeCandidate(primary, options);
        if (secondary is null) return await primaryTask.ConfigureAwait(false);

        options.Log?.Invoke(
            $"{LocalName}：下载源 {primary.Id} 在 {hedgeDelay}ms 内无数据，同时向下载源 {secondary.Id} 发起请求竞速");
        var secondaryTask = OpenAttemptAsync(chunk, secondary, options, ctx, timeout, firstThread, cancellationToken);

        var pending = new List<Task<ChunkAttempt>> { primaryTask, secondaryTask };
        Exception? lastError = null;
        while (pending.Count > 0)
        {
            var done = await Task.WhenAny(pending).ConfigureAwait(false);
            pending.Remove(done);
            try
            {
                var winner = await done.ConfigureAwait(false);
                Interlocked.Increment(ref winner.Source.HedgeWins);
                foreach (var loser in pending)
                {
                    var loserSource = ReferenceEquals(loser, primaryTask) ? primary : secondary;
                    Interlocked.Increment(ref loserSource.HedgeLosses);
                    _ = DiscardAttemptAsync(loser);
                }
                options.Log?.Invoke(
                    $"{LocalName}：竞速胜出下载源 {winner.Source.Id}（首包 {winner.ElapsedMilliseconds}ms），已断开较慢的下载源");
                return winner;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                lastError = ex; // 先完成的是失败：继续等另一个源
            }
        }
        throw lastError ?? new TimeoutException("所有候选下载源均未能返回数据。");
    }

    /// <summary>落败尝试的后台清理：等它自己结束（多半是取消）再释放，异常一律吞掉。</summary>
    private static async Task DiscardAttemptAsync(Task<ChunkAttempt> task)
    {
        try
        {
            var attempt = await task.ConfigureAwait(false);
            attempt.Dispose();
        }
        catch
        {
            // 落败尝试自身的失败无需上报
        }
    }

    // ===================== 下载主体 =====================

    public async Task RunChunkAsync(
        Chunk chunk, DownloadOptions options, EngineContext ctx, CancellationToken cancellationToken)
    {
        var source = chunk.Source;
        var firstThread = chunk.Start == 0 && FileSize == -2;

        var connectAverage = ConnectAverage;
        // 从未送达过任何字节的源（被墙 / 建连后永不发数据）：不要按失败次数把超时越放越大
        //（15s→30s 会让这类源在收尾阶段一个文件白等半分钟，进度条长时间 0 B/s），
        // 改用更短的快判超时，尽快判死换源。已经吐过数据的源仍按老公式放宽，避免误伤慢速镜像。
        var neverDelivered = Interlocked.Read(ref source.DeliveredBytes) == 0;
        var timeout = neverDelivered
            ? Math.Min(options.NeverDeliveredConnectTimeoutMilliseconds, options.ConnectTimeoutMilliseconds)
            : Math.Min(Math.Max(connectAverage < 0 ? options.MinConnectTimeoutMilliseconds : connectAverage, options.MinConnectTimeoutMilliseconds) * (1 + source.FailCount),
                options.ConnectTimeoutMilliseconds);
        // 记下本次超时：文件级退避的基准要用它（退避力度应与「源有多不健康」成正比）
        source.LastAttemptTimeoutMilliseconds = timeout;
        chunk.Phase = ChunkPhase.Connecting;

        HttpRequestMessage? request = null;
        HttpResponseMessage? response = null;
        Stream? responseStream = null;
        FileStream? fileStream = null;
        long contentLength = 0;
        int readCount;

        try
        {
            if (source.IsFailed && source.SingleChunk != chunk) return;

            // ---------- 建连 + 响应校验 + 首包 ----------
            // 首块可对冲：主源迟迟不给数据时立即并行请求另一个源，谁先吐首包谁继续，
            // 另一个连接当场断开（官方源能建连却不发数据时，从 30 秒超时缩短到约 1 秒换源）
            var attempt = ShouldHedge(options, firstThread, source)
                ? await OpenWithHedgeAsync(chunk, source, options, ctx, timeout, firstThread, cancellationToken).ConfigureAwait(false)
                : await OpenAttemptAsync(chunk, source, options, ctx, timeout, firstThread, cancellationToken).ConfigureAwait(false);

            source = attempt.Source;
            chunk.Source = source;
            contentLength = attempt.ContentLength;
            request = attempt.Request;
            response = attempt.Response;
            responseStream = attempt.Stream!;
            var buffer = attempt.Buffer;
            readCount = attempt.FirstCount;
            attempt.Detach();   // 连接所有权移交本方法的 finally
            attempt.Dispose();  // 此时仅释放 CTS

            if (State == DownloadFileState.Canceled) return;
            // 这条连接属于上一代（文件已被 Reset 改走整文件重下）：直接丢弃，
            // 绝不能让它参与后续流程——否则会以「文件大小未知」等名义把健康源判成死源
            //（真机 Forge 安装：9MB installer 正常从镜像下载时，镜像被这么误杀，随后全程回落到 30KB/s 的官方源）。
            if (chunk.Superseded) return;

            // 首块在拿到响应头之前不知道区间右端：这里补登一次，此后区间不再变动。
            // 登记之后 End() 不再回读可变的 FileSize，切割又只能缩短右端，
            // 写循环的钳制才真正有边界（旧实现每次反推区间，边界会在飞行中被改小）。
            if (chunk.Start == 0 && chunk.RangeEnd == Chunk.NoRangeEnd && !IsUnknownSize && FileSize >= 0)
                chunk.SetRangeEnd(FileSize - 1);

            chunk.Phase = ChunkPhase.Reading;
            SetState(DownloadFileState.Reading);

            // ---------- 创建缓存 ----------
            var useMemory = IsNoSplit;
            if (useMemory)
            {
                chunk.TempPath = null;
                // 续传/换源时已有缓存必须保留（含已下载数据），否则断点数据会丢失导致合并后哈希不一致
                if (_cache is null) _cache = new MemoryStream();
            }
            else
            {
                chunk.TempPath = Path.Combine(ctx.TempFolder, $"{Uuid}_{chunk.Start:x16}_{Random.Shared.Next(0, 999999)}.tmp");
                fileStream = new FileStream(chunk.TempPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 64);
            }

            // ---------- 读取循环 ----------
            // 首包已由 attempt 读好（buffer / readCount），此处直接进入写入循环
            var firstDataTime = -1L;
            var stallTimeout = options.ReadStallTimeoutMilliseconds;
            while ((IsUnknownSize || chunk.Undone(this) > 0) && readCount > 0 && !cancellationToken.IsCancellationRequested)
            {
                if (State >= DownloadFileState.Merging) break;
                if (source.IsFailed && source.SingleChunk != chunk) break;
                // 已被 Reset 作废或被续传分块接管：立刻停手，别再往已删除/已废弃的临时文件里写
                if (chunk.Superseded) break;

                await ctx.SpeedGate.AcquireAsync(cancellationToken).ConfigureAwait(false);
                var real = (int)(IsUnknownSize ? readCount : Math.Min((long)readCount, chunk.Undone(this)));
                ctx.SpeedGate.Consume(real);

                var delta = chunk.LastReceiveTime < 0 ? 0 : Environment.TickCount64 - chunk.LastReceiveTime;

                if (chunk.Done == 0)
                {
                    chunk.Phase = ChunkPhase.Downloading;
                    SetState(DownloadFileState.Downloading);
                    firstDataTime = Environment.TickCount64;
                    Interlocked.Increment(ref _connectCount);
                    Interlocked.Add(ref _connectTimeTotal, Environment.TickCount64 - chunk.InitTime);
                }
                source.FailCount = 0;
                source.HardFailCount = 0;
                source.RateLimit403Count = 0;
                Interlocked.Add(ref source.DeliveredBytes, real);
                Interlocked.Add(ref ctx.TotalBytesDone, real);
                Interlocked.Add(ref DownloadDone, real);
                Interlocked.Add(ref BytesDownloaded, real);
                chunk.Done += real;
                if (useMemory) _cache!.Write(buffer, 0, real);
                else await fileStream!.WriteAsync(buffer.AsMemory(0, real), cancellationToken).ConfigureAwait(false);

                if (!IsUnknownSize && chunk.Undone(this) == 0) break;

                // 速度过慢检测（停滞断开）
                if (chunk.LastReceiveTime > 0 && delta > 5000 && delta > real && source.SingleChunk == null)
                    throw new TimeoutException($"由于速度过慢断开链接，下载 {real} B，消耗 {delta} ms。");
                chunk.LastReceiveTime = Environment.TickCount64;

                // 速度过慢检测（换源续传）：连接还活着但平均速度长期过低时，保留断点换其他源继续
                if (firstDataTime > 0 && ShouldRotateSlowSource(chunk, options, firstDataTime))
                {
                    var average = chunk.Done * 1000.0 / Math.Max(1, Environment.TickCount64 - firstDataTime);
                    Interlocked.Increment(ref _slowRotateCount);
                    options.Log?.Invoke($"{LocalName}：下载源速度过慢（约 {average / 1024:0.#} KB/s），保留断点换源续传");
                    break; // 正常结束判定会因 Undone > 0 将本分块标记为 Canceled，由调度器从断点续传
                }

                readCount = await ctx.ReadWithTimeout(responseStream, buffer, stallTimeout, cancellationToken).ConfigureAwait(false);
            }

            // ---------- 结束判定 ----------
            bool undoneLeft;
            lock (ChunksLock) undoneLeft = !IsUnknownSize && chunk.Undone(this) > 0;
            if (chunk.Superseded || State == DownloadFileState.Canceled ||
                (source.IsFailed && source.SingleChunk != chunk) || undoneLeft)
            {
                chunk.Phase = ChunkPhase.Canceled;
                options.Log?.Invoke($"{LocalName}：分块中断");
            }
            else if (readCount == 0 && !IsUnknownSize && chunk.Undone(this) > 0)
            {
                throw new Exception(
                    $"返回的 ContentLength 过多：ContentLength 为 {contentLength}，但获取到的总数据量仅为 {chunk.Done}（全文件总数据量 {DownloadDone}）");
            }
            else
            {
                chunk.Phase = ChunkPhase.Finished;
            }
        }
        catch (Exception ex)
        {
            // 分块已被 Reset 作废：本次失败只是上一代连接的残响，不能计入下载源失败次数，
            // 否则会禁用掉正在正常工作的源（真机 Forge installer 场景）。
            if (chunk.Superseded)
            {
                chunk.Phase = ChunkPhase.Canceled;
                return;
            }
            if (ex is HttpStatusCodeException { StatusCode: 416 })
                ex = new RangeNotSupportedException(ex.Message);
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested) throw;
            // 连接/响应超时产生的 OCE（主令牌未取消）：转义为明确的超时异常，避免误导性的"操作已取消"
            if (ex is OperationCanceledException)
                ex = new TimeoutException($"连接或响应超时（上限 {timeout}ms）：{source.Url}", ex);
            // 与 VB 对齐（ModNet.vb NetThread 的 Catch）：每次分块失败都必须留痕。
            // 此前普通失败（非禁用路径）完全静默，UI 表现为无报错的"卡死"，日志无从排查
            options.Log?.Invoke(ex is TimeoutException
                ? $"{LocalName}：超时（{timeout}ms），{ex.Message}"
                : $"{LocalName}：出错，{ex.Message}");
            OnChunkFailure(chunk, ex, options, ctx);
        }
        finally
        {
            // 记录本分块的实测吞吐：多源并行靠它判断谁是慢源（失败不影响主流程）
            try { UpdateSourceSpeed(chunk); } catch { /* 忽略 */ }
            request?.Dispose();
            response?.Dispose();
            responseStream?.Dispose();
            fileStream?.Dispose();
            ctx.OnChunkExited();
            // 归还全局并发名额（调度器在启动分块前已占用）
            options.SharedBudget?.Release();
            // 归还主机并发名额（在 TryBeginChunk 中占用）
            HostConcurrency.Exit(chunk.HostKey);
            // 合并判定：只认「数据是否已齐」，不再要求触发分块自身正常结束——
            // 末块因换源/失败退场时若跳过合并，本文件就再没人推进（进度停在 99%，
            // 调度器又因 DownloadDone 已达 FileSize 不补分块，也无未下载区间可续传）。
            // 真正的写入竞态由 MergeAsync 的前置条件（无分块仍在写 .tmp）兜住。
            if (IsDataComplete && State < DownloadFileState.Merging)
                await MergeAsync(options, ctx, cancellationToken).ConfigureAwait(false);
        }
    }

    private static void ApplyBrowserHeaders(HttpRequestMessage request, DownloadFileRequest fileRequest, string url)
    {
        if (fileRequest.HeaderProvider is not null)
        {
            foreach (var (key, value) in fileRequest.HeaderProvider(url))
                request.Headers.TryAddWithoutValidation(key, value);
            return; // 自定义请求头拥有最高优先级，直接接管
        }
        if (!fileRequest.SimulateBrowserHeaders) return;
        // UA 由共享客户端的全局默认浏览器头统一提供，这里只补 Referer，避免叠加多个 UA 头。
        request.Headers.Referrer = new Uri("https://www.minecraft.net/");
    }

    private void CheckDiskSpace(long contentLength, DownloadOptions options)
    {
        var targetDrive = Path.GetPathRoot(Path.GetFullPath(Request.LocalPath));
        if (string.IsNullOrEmpty(targetDrive)) return;
        var drive = DriveInfo.GetDrives().FirstOrDefault(d =>
            string.Equals(d.Name, targetDrive, StringComparison.OrdinalIgnoreCase));
        if (drive is null) return;
        if (drive.TotalFreeSpace < contentLength + 5L * 1024 * 1024)
            throw new Exception(
                $"{drive.Name} 盘空间不足，无法进行下载。需要至少 {contentLength + 5L * 1024 * 1024} 空间，但当前仅剩余 {drive.TotalFreeSpace}。");
    }

    // ===================== 失败处理 =====================

    private void OnChunkFailure(Chunk chunk, Exception ex, DownloadOptions options, EngineContext ctx)
    {
        var message = ex.Message;
        // 状态码判定必须走类型化检查：异常文本是「错误码 429，url」不含括号，
        // 此前 message.Contains("(429)") 形态的匹配永远为假，限速/禁用规则全是死代码
        // （真机日志实锤：429 风暴期间源始终未被禁用、未被限速）。
        var statusCode = (ex as HttpStatusCodeException)?.StatusCode
                         ?? (ex.InnerException as HttpStatusCodeException)?.StatusCode;
        // BMCLAPI 返回的 403 不是「死源」，是限流/风控：同一 TLS 指纹请求过密即回 403
        // （实锤：curl 同链路 200 且完整下载；.NET 侧换 UA / Referer / HTTP 版本一律 403，
        // 静置一段时间后自行恢复）。必须按限速处理（冷却 + 不计失败次数），
        // 否则几十次 403 会累加到阈值把唯一可用的镜像源禁用，整单 download_failed。
        var isMirrorRateLimited = statusCode == 403 &&
            chunk.Source.Url.Contains("bmclapi", StringComparison.OrdinalIgnoreCase);
        // 但「一直 403」就不是限流而是死源，必须能收敛，否则任务会永久重试、既不换源也不 Fail：
        //  · 从未吐过字节 + 连续 2 次 403 → 立刻按死源处理（走常规退避，不死等 5 秒冷却）
        //  · 已经吐过字节（真·限流）→ 容许 MaxMirror403Tolerated 次，之后同样按死源处理
        if (isMirrorRateLimited)
        {
            var strikes = Interlocked.Increment(ref chunk.Source.RateLimit403Count);
            var neverDelivered = Interlocked.Read(ref chunk.Source.DeliveredBytes) == 0;
            if ((neverDelivered && strikes >= 2) || strikes > MaxMirror403Tolerated)
                isMirrorRateLimited = false;
        }
        // 主机惩罚：失败后对该主机冷却一段时间再发起新连接。
        // 429/503/镜像 403 是限速信号，冷却更久（真机 NeoForge 安装：分块失败后每 20ms 重拉 →
        // 数十并发 Range 请求把 BMCLAPI 打出 429 → 全线 0 B/s 卡死）。
        var isRateLimited = isMirrorRateLimited || statusCode is 429 or 503 ||
                            message.Contains("(429)") || message.Contains("(503)");

        // FailCount 既驱动分块退避的指数增长，也参与「判死」。限速必须继续计入退避
        //（否则 429/403 会以 tick 频率重拉，形成请求风暴——InstantFailures 用例守这条），
        // 但不应把源判死，故判死另用 HardFailCount。
        Interlocked.Increment(ref chunk.Source.FailCount);
        if (!isRateLimited) Interlocked.Increment(ref chunk.Source.HardFailCount);
        // 记录失败时刻与次数（必须先于 Phase 变更，确保调度线程看到 Canceled 时退避时间已可见）：
        // 断点续传按指数退避重试，避免「失败即重拉」的请求风暴
        chunk.FailTime = Environment.TickCount64;
        chunk.FailCount++;
        chunk.Phase = ChunkPhase.Canceled;
        chunk.Source.Error = ex;

        HostStartThrottle.Penalize(chunk.Source.Url,
            isRateLimited ? options.RateLimitCooldownMilliseconds : options.RetryBackoffMilliseconds);

        // 零进展计数：本次分块一个字节都没收到 → 该源在空转（建连成功但不发数据、或被墙）。
        // 一旦有进展就清零。429/503 是限速而非死源，不计入（走冷却重试）。
        if (chunk.Done > 0) chunk.Source.ZeroProgressFails = 0;
        else if (!isRateLimited) Interlocked.Increment(ref chunk.Source.ZeroProgressFails);

        // 是否还有别的可用源可切：只有存在备选时才敢快速判定死源，否则会把自己逼到无源可用
        bool hasOtherSource;
        lock (ChunksLock) hasOtherSource = Sources.Any(s => !ReferenceEquals(s, chunk.Source) && !s.IsFailed);

        var isRangeNotSupported = ex is RangeNotSupportedException || statusCode == 416 || message.Contains("(416)");
        var isDiskFull = message.Contains("空间不足");
        if (isRangeNotSupported)
        {
            // 不支持 Range ≠ 死源。BMCLAPI 就属于这类：它会无视 Range 头直接回 200 全量。
            // 旧逻辑把它当「Range 问题」直接禁用，于是国内唯一能用的镜像被扔掉，
            // 只剩被墙/限速的官方 maven，整单必然 download_failed。
            // 正确做法：标记该源不支持分段，改走单线程整文件下载（下文 TryBeginChunk 的单线程分支）。
            chunk.Source.RangeUnsupported = true;
            _singleThreadSource = chunk.Source;
            options.Log?.Invoke($"{LocalName}：下载源 {chunk.Source.Id} 不支持分段，改为单线程整文件下载");
            Reset(options);
            State = DownloadFileState.WaitingToDownload;
            return;
        }
        var shouldDisableSource =
            statusCode is 502 or 404 || message.Contains("(502)") || message.Contains("(404)") ||
            message.Contains("未能解析") || message.Contains("无返回数据") || isDiskFull ||
            ((statusCode is 403 or 429 || message.Contains("(403)") || message.Contains("(429)")) &&
                !chunk.Source.Url.Contains("bmclapi", StringComparison.OrdinalIgnoreCase)) ||
            // 死源快判：连续 2 次零进展且还有别的源可用 → 立刻换源。
            // 原实现只有「从未送达过字节」才算死源，源只要曾吐过几个字节就要攒满
            // MaxConcurrentChunks+2 次（30 秒 × 35~67 ≈ 十几到几十分钟）才禁用，
            // 这正是真机上「卡在 2% 好久突然就好了」的时间来源。
            (chunk.Source.ZeroProgressFails >= 2 && hasOtherSource) ||
            // 从未送达任何字节且已连续失败多次：按死源处理（连接挂起的源往往永远无法送达），
            // 避免按 MaxConcurrentChunks+2 的宽容阈值拖上十余分钟（真机 NeoForge 安装卡 2% 复现）
            (chunk.Source.HardFailCount >= NeverDeliveredDisableFailCount && Interlocked.Read(ref chunk.Source.DeliveredBytes) == 0) ||
            (chunk.Source.HardFailCount >= Math.Clamp(options.MaxConcurrentChunks, 5, 30) && DownloadDone < 1) ||
            chunk.Source.HardFailCount > options.MaxConcurrentChunks + 2;

        if (shouldDisableSource)
        {
            bool thisThreadDisables;
            lock (ChunksLock)
            {
                thisThreadDisables = !chunk.Source.IsFailed || chunk.Source.SingleChunk == chunk;
                if (thisThreadDisables) chunk.Source.IsFailed = true;
            }
            if (thisThreadDisables)
            {
                options.Log?.Invoke($"{LocalName}：下载源被禁用（{chunk.Source.Id}，Range 问题：{isRangeNotSupported}）：{chunk.Source.Url}");
                options.LogWarn?.Invoke(ex, $"下载源 {chunk.Source.Id} 已被禁用");
                lock (ChunksLock)
                {
                    var onceList = _onceSources.ToList();
                    onceList.Remove(chunk.Source);
                    _onceSources.Clear();
                    foreach (var s in onceList) _onceSources.Enqueue(s);
                    if (chunk.Source.SingleChunk == chunk) chunk.Source.SingleChunk = null;
                }

                bool hasMultiSource, hasOnce, inOnceMode;
                lock (ChunksLock)
                {
                    hasMultiSource = Sources.Any(s => !s.IsFailed);
                    hasOnce = _onceSources.Count > 0;
                    inOnceMode = !hasMultiSource && hasOnce;
                }

                if (isDiskFull)
                {
                    Fail(ex);
                }
                else if (hasMultiSource)
                {
                    // 还有可用源，继续（可见性：静默重试也要留痕，否则 UI 上表现为"卡死"）
                    options.LogWarn?.Invoke(ex,
                        $"{LocalName}：分块失败，自动换源重试（第 {chunk.Source.FailCount} 次，源 {chunk.Source.Id}）");
                }
                else if (inOnceMode)
                {
                    // 单线程模式：换下一个源重来
                    Reset(options);
                    State = DownloadFileState.WaitingToDownload;
                }
                else if (!_retried)
                {
                    // 首次整体失败：把所有源转入单线程逐个重试
                    if (!isRangeNotSupported) options.LogWarn?.Invoke(ex, $"{LocalName}：文件下载失败，正在自动重试……");
                    _retried = true;
                    lock (ChunksLock)
                    {
                        _onceSources.Clear();
                        foreach (var source in Sources)
                        {
                            source.SingleChunk = null;
                            // 整体重试前重置失败标志：否则已判死的源原样入队，
                            // once 模式反复对它空转（403/超时 → Reset → 再 Peek 同一死源），永久 0 B/s。
                            source.IsFailed = false;
                            source.FailCount = 0;
                            source.HardFailCount = 0;
                            source.ZeroProgressFails = 0;
                            source.Error = null;
                            _onceSources.Enqueue(source);
                        }
                    }
                    // 文件级退避闸门同步归零：整体重试是有意换一批源重来，源计数既已归零，
                    // 闸门若继续累加，退避会一路涨到 ×8（12s/轮）——挂起源场景下每轮失败只需 150ms，
                    // 却在闸门前白等 12s，once 模式两个死源轮流触发 Reset，退避只增不减，
                    // 整单从 17s 拖到 132s（NeverDeliveredDeadSources 用例守这条）。
                    Interlocked.Exchange(ref _noHeaderFails, 0);
                    Interlocked.Exchange(ref _nextAttemptAllowed, 0);
                    Reset(options);
                    State = DownloadFileState.WaitingToDownload;
                }
                else
                {
                    options.Log?.Invoke($"{LocalName}：已无可用下载源，下载失败");
                    Exception? example = null;
                    lock (ChunksLock)
                    {
                        foreach (var source in Sources)
                        {
                            if (source.Error is not null)
                            {
                                example = source.Error;
                                options.LogWarn?.Invoke(source.Error, $"下载源 {source.Url} 禁用原因");
                            }
                        }
                    }
                    Fail(example ?? ex);
                }
            }
        }

        // 单线程兜底模式：当前源失败即出队换下一个，失败源不能留在队首反复空转。
        if (chunk.Source.SingleChunk == chunk)
        {
            lock (ChunksLock)
            {
                chunk.Source.SingleChunk = null;
                _onceSources = new Queue<DownloadSource>(
                    _onceSources.Where(s => !ReferenceEquals(s, chunk.Source)));
            }
        }

        // 首分块失败（从未收到响应头，FileSize 仍为 -2）：清空重来，并让调度器重新认领。
        // 修复前只 Reset 不设状态：多文件并行时该文件 State 停在 Connecting，调度器既不认为它在等待、
        // 又因全局速度够快不补线程、也没有 broken chunk 可续传 → 永久卡死（真机 NeoForge 安装卡死根因）。
        // 已失败（Canceled）的文件不能覆盖回等待态，否则引擎会重复调度一个已放弃的任务。
        if (FileSize == -2)
        {
            // 分块会被 Reset 清掉，退避必须由文件级闸门接手：连续首包失败按 ×1/×2/×4/×8 递增，
            // 否则每次重来都是「100ms 主机冷却 + 新分块 ×1 退避」，重试节奏恒定，形成请求风暴。
            var fails = Interlocked.Increment(ref _noHeaderFails);
            var backoff = Math.Min(8, 1 << Math.Min(Math.Max(fails - 1, 0), 3));
            var baseDelay = isRateLimited
                ? Math.Max(options.RateLimitCooldownMilliseconds, options.RetryBackoffMilliseconds)
                : options.RetryBackoffMilliseconds;
            // 退避基准与「源有多不健康」挂钩：
            // 快判超时（从未送达字节的源）的超时往往只有几百毫秒，它每次失败本身已经耗掉整个超时，
            // 天然是低频的；若再叠加固定 1500ms 起的指数退避就是过度惩罚——
            // 死源要在少数几次内被剔除，而不是每个死源各自享受 ×8 的退避
            //（实测 NeverDeliveredDeadSources 从 16s 涨到 107s）。
            // 因此基准取「本轮实际超时」与「配置基线」中的较小者：慢源（秒级超时）不受影响，
            // 快判源退避随之收紧；而每一次失败都已经消耗了 timeout，退避总量仍然单调递增。
            if (!isRateLimited)
            {
                var attemptTimeout = chunk.Source.LastAttemptTimeoutMilliseconds;
                if (attemptTimeout > 0 && attemptTimeout < baseDelay)
                    baseDelay = attemptTimeout;
            }
            var until = Environment.TickCount64 + baseDelay * backoff;
            if (until > Interlocked.Read(ref _nextAttemptAllowed)) Interlocked.Exchange(ref _nextAttemptAllowed, until);
            Reset(options);
            if (State < DownloadFileState.Canceled)
                State = DownloadFileState.WaitingToDownload;
        }
    }

    /// <summary>最近一次「有活动分块或已完成」的时刻，用于兜底重启的静默时长统计。</summary>
    public long IdleSince;

    /// <summary>
    /// 兜底重启：没有任何活动分块、却仍有未下载区间时（区间被孤儿化），清空重下。
    /// 只作为最后防线，正常情况下不应触发（真机曾因此永久卡在 66%）。
    /// </summary>
    public bool ForceRestart(DownloadOptions options)
    {
        lock (ChunksLock)
        {
            if (Chunks.Any(c => !c.IsEnded)) return false;
        }
        if (++_forceRestartCount > MaxForceRestartAttempts)
        {
            options.Log?.Invoke($"{LocalName}：多次兜底重启后仍无进展，判定下载失败");
            Fail(new TimeoutException($"多次兜底重启后仍无进展，下载失败：{LocalName}"));
            return false;
        }
        options.Log?.Invoke($"{LocalName}：长时间无进展且仍有未下载数据，重新开始下载");
        Reset(options);
        State = DownloadFileState.WaitingToDownload;
        return true;
    }

    private void Reset(DownloadOptions options)
    {
        FileSize = -2;
        IsUnknownSize = false;
        _cache?.Dispose();
        _cache = null;
        lock (ChunksLock)
        {
            // 仍在读的分块必须先「作废」：Reset 只清列表不打断它们，
            // 它们会继续往 DownloadDone 里累加字节 —— 而这些字节对应的临时文件已被删除，
            // 于是 DownloadDone 虚高到 FileSize → 触发一次「合并 0 个分块」的空文件落地
            //（真机 Forge 安装：mixin-0.8.7.jar 反复空转 40 秒就是这么来的）。
            foreach (var live in Chunks)
            {
                live.Superseded = true;
                if (!live.IsEnded) live.Phase = ChunkPhase.Canceled;
            }
            foreach (var chunk in Chunks.Where(c => c.TempPath is not null))
            {
                try { if (chunk.TempPath is not null) File.Delete(chunk.TempPath); } catch { }
            }
            Chunks.Clear();
        }
        Interlocked.Add(ref BytesDownloaded, -DownloadDone);
        DownloadDone = 0;
    }

    // ===================== 合并与收尾 =====================

    /// <summary>
    /// 合并分块、校验并落地。
    /// <para/>前置条件（缺一不可，均由本方法在锁内判定）：数据已齐、且**没有任何分块仍在写自己的
    /// .tmp**。先前的实现只要某个分块把 DownloadDone 顶到 FileSize 就立刻合并，而其它分块可能
    /// 还在写 —— 合并端打开同一 .tmp 直接 IOException，3 次重试（间隔 0.5s/1s）全撞在同一个仍在
    /// 写的文件上，随后被当成「下载源故障」禁用掉一个健康源并判整个文件失败：真机 Fabric 安装
    /// 卡在 99.8% 约两分钟后失败，就是这个链路。
    /// </summary>
    public bool TryBeginMerge()
    {
        lock (ChunksLock)
        {
            if (!IsDataComplete) return false;
            // 零分块绝不能进合并：那会「合并」出 0 字节文件，校验必然失败，
            // 白白多跑一整轮重下（真机 Forge 安装：mixin-0.8.7.jar 因此空转 40 秒）。
            if (Chunks.Count == 0) return false;
            // 有分块仍在建连/读取/下载：它随时可能继续往 .tmp 里写，此时合并必撞「文件被占用」。
            // 直接作罢，由该分块自己的收尾逻辑再次进来（调度器另有一道兜底触发，保证不会无人推进）。
            if (Chunks.Any(c => c.Phase is ChunkPhase.Connecting or ChunkPhase.Reading or ChunkPhase.Downloading)) return false;
            // 合并入口唯一化：调度器兜底触发与分块收尾可能同时到达，二者只能有一个真正开始合并
            if (Interlocked.Exchange(ref _mergeEntered, 1) == 1) return false;
            if (State < DownloadFileState.Merging) State = DownloadFileState.Merging;
            return true;
        }
    }

    internal async Task MergeAsync(
        DownloadOptions options, EngineContext ctx, CancellationToken cancellationToken, bool claimed = false)
    {
        // claimed=true 表示调用方（调度器）已经用 TryBeginMerge 拿到合并租约并置好状态，
        // 这里不能再抢一次——重复抢占会让本次调用静默返回，文件永远停在「合并中」。
        if (!claimed && !TryBeginMerge()) return;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Request.LocalPath)!);
                if (File.Exists(Request.LocalPath)) File.Delete(Request.LocalPath);

                lock (ChunksLock)
                {
                    if (IsNoSplit)
                    {
                        options.Log?.Invoke($"{LocalName}：下载结束，从内存输出文件");
                        using var output = new FileStream(Request.LocalPath, FileMode.Create, FileAccess.Write);
                        _cache!.Position = 0;
                        _cache.CopyTo(output);
                    }
                    else
                    {
                        var ordered = Chunks.Where(c => c.Done > 0 && c.TempPath is not null)
                            .OrderBy(c => c.Start).ToList();
                        var single = ordered.Count == 1 ? ordered[0] : null;
                        var singleCoversAll = single is not null && single.Start == 0 &&
                            (IsUnknownSize || single.EffectiveDone(this) >= FileSize);
                        if (single is not null && singleCoversAll)
                        {
                            options.Log?.Invoke($"{LocalName}：下载结束，仅有一个分块，无需合并");
                            // 同卷优先 Move，免去一次全量拷贝（大文件收益明显）；跨卷回退为复制
                            try
                            {
                                File.Move(single.TempPath!, Request.LocalPath, overwrite: true);
                            }
                            catch
                            {
                                File.Copy(single.TempPath!, Request.LocalPath, overwrite: true);
                                File.Delete(single.TempPath!);
                            }
                            single.TempPath = null;
                        }
                        else
                        {
                            options.Log?.Invoke($"{LocalName}：下载结束，开始合并 {ordered.Count} 个分块");
                            using var output = new FileStream(
                                Request.LocalPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 64);
                            // 预分配最终长度：按偏移写入时，缺口会以 0 字节留在文件里而不是把文件截短，
                            // 后面的大小校验才有意义
                            if (!IsUnknownSize && FileSize > 0) output.SetLength(FileSize);
                            MergeByOffset(output, ordered);
                        }
                    }
                }

                // 校验
                var checkError = Check?.Validate(Request.LocalPath);
                if (checkError is null && !IsUnknownSize && Check is not null)
                {
                    if (Check.ActualSize == -1)
                    {
                        checkError = new FileCheckRule { ActualSize = FileSize }.Validate(Request.LocalPath);
                    }
                    else if (Check.ActualSize != FileSize)
                    {
                        checkError = $"文件大小不一致：任务校验要求为 {Check.ActualSize}，请求结果为 {FileSize}";
                    }
                }
                if (checkError is not null)
                {
                    lock (ChunksLock)
                    {
                        foreach (var chunk in Chunks)
                            options.Log?.Invoke(
                                $"- 分块 {chunk.Start}~{chunk.End(this)}，已下载 {chunk.Done}（有效 {chunk.EffectiveDone(this)}），状态 {chunk.Phase}");
                    }
                    throw new MergeVerifyException(checkError);
                }

                // 清理分块临时文件
                if (!IsNoSplit)
                {
                    lock (ChunksLock)
                    {
                        foreach (var chunk in Chunks)
                        {
                            if (chunk.TempPath is not null)
                            {
                                try { File.Delete(chunk.TempPath); } catch { }
                                chunk.TempPath = null;
                            }
                        }
                    }
                }
                Finish();
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                if (State > DownloadFileState.Merging) return;

                // 校验不过 = 分块数据本身有问题，重合并没有意义，只能整文件重下（有次数上限）
                if (ex is MergeVerifyException)
                {
                    // 覆盖缺口型失败能定位到具体区间：按开关只丢重复块、只补缺口，
                    // 把「28.6 MB 里 27 MB 已下好、只差一段」的场合从整文件重下压成补一小段。
                    if (ex is MergeCoverageException coverage &&
                        TrySalvageCoverage(options, coverage, out var retryMerge))
                    {
                        if (retryMerge) continue; // 重复块已剔除、覆盖已齐，直接重跑合并
                        return;                   // 缺口已登记为待下载区间，交给调度器续传
                    }

                    if (++_verifyFailureCount > MaxVerifyRestarts)
                    {
                        Fail(ex);
                        return;
                    }
                    options.LogWarn?.Invoke(ex, $"{LocalName}：校验不通过，整文件重下（第 {_verifyFailureCount} 次）");
                    Interlocked.Exchange(ref _mergeEntered, 0);
                    Reset(options);
                    State = DownloadFileState.WaitingToDownload;
                    return;
                }

                options.LogWarn?.Invoke(ex, $"合并文件出错，第 {attempt} 次尝试（{LocalName}）");
                if (attempt >= MergeAttempts)
                {
                    try { File.Delete(Request.LocalPath); } catch { }
                    // 合并是本地 I/O 问题：既不归罪下载源（禁用健康源会把整个文件逼死），
                    // 也不 Reset 丢弃分块（整文件重下正是「卡在 99% 两分钟」的由来）。
                    Fail(new IOException(
                        $"本地合并文件失败（已重试 {MergeAttempts} 次，与下载源无关）：{ex.Message}", ex));
                    return;
                }
                // 退避必须长于「最后一分块收尾」的耗时，否则重试全撞在同一个仍被写的文件上
                await Task.Delay(300 * (1 << (attempt - 1)), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 按**字节偏移**把各分块的有效字节写进 output，并校验区间覆盖（缺口或重叠直接抛
    /// <see cref="MergeCoverageException"/>，且**在落盘之前**就判定）。
    /// <para/>旧实现是「按 Start 排序后把每个分块的 Done 个字节依次 append」：只要某一段落被
    /// 切给新分块而旧分块已经多写过一遍，同一段字节就在结果文件里出现两次，文件比 FileSize 长
    /// （真机 30,423,278 B vs 29,975,184 B，随即触发整文件重下，慢网下 5 分钟无进展）。
    /// 按偏移写 + 覆盖校验后，这类重复在落地前就会被挡住并给出具体区间。
    /// </summary>
    internal void MergeByOffset(FileStream output, IReadOnlyList<Chunk> chunks)
    {
        if (!IsUnknownSize)
        {
            var plan = BuildCoveragePlan(chunks);
            if (plan.Gaps.Count > 0 || plan.DuplicateBytes > 0)
                throw new MergeCoverageException(BuildCoverageMessage(plan), plan.Gaps);
            chunks = plan.Accepted;
        }

        var buffer = new byte[1024 * 256];
        foreach (var chunk in chunks)
        {
            var length = chunk.EffectiveDone(this);
            if (length <= 0 || chunk.TempPath is null) continue;

            output.Position = chunk.Start;
            // FileShare.Read：写入方若因调度竞争仍在收尾，也不至于立刻互斥失败
            using var temp = new FileStream(
                chunk.TempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 64, FileOptions.SequentialScan);
            var remaining = length;
            while (remaining > 0)
            {
                var read = temp.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (read <= 0) throw new IOException($"分块文件意外结束：{chunk.TempPath}");
                output.Write(buffer, 0, read);
                remaining -= read;
            }
        }
    }

    /// <summary>一次覆盖计算的结果：哪几块可用、丢掉了多少重复字节、还缺哪几段。</summary>
    internal sealed class CoveragePlan
    {
        public List<Chunk> Accepted { get; } = [];
        public List<(long Start, long End)> Gaps { get; } = [];
        public long AcceptedBytes;
        public long DuplicateBytes;
        public int DuplicateChunks;
    }

    /// <summary>
    /// 计算当前分块对文件的**唯一覆盖**。按 Start 排序后贪心接受：与已接受区间重叠的分块整块丢弃
    /// （分块数据是从 Start 起连续写的，前段重了就没法只保留后段），中间空出来的区间记为缺口。
    /// </summary>
    internal CoveragePlan BuildCoveragePlan(IEnumerable<Chunk> chunks)
    {
        var plan = new CoveragePlan();
        var ordered = chunks
            .Where(c => c.TempPath is not null && c.EffectiveDone(this) > 0)
            .OrderBy(c => c.Start)
            .ToList();
        var expected = 0L;
        foreach (var chunk in ordered)
        {
            var length = chunk.EffectiveDone(this);
            var first = chunk.Start;
            var last = first + length - 1;
            if (first < expected)
            {
                plan.DuplicateBytes += length;
                plan.DuplicateChunks++;
                continue;
            }
            if (first > expected) plan.Gaps.Add((expected, first - 1));
            plan.Accepted.Add(chunk);
            plan.AcceptedBytes += length;
            expected = last + 1;
        }
        if (!IsUnknownSize && FileSize > expected) plan.Gaps.Add((expected, FileSize - 1));
        return plan;
    }

    private string BuildCoverageMessage(CoveragePlan plan)
    {
        var parts = new List<string>();
        if (plan.Gaps.Count > 0)
            parts.Add("缺口 " + string.Join("、", plan.Gaps.Select(g => $"{g.Start}~{g.End}")));
        if (plan.DuplicateChunks > 0)
            parts.Add($"重复分块 {plan.DuplicateChunks} 个（{plan.DuplicateBytes} B）");
        return $"分块覆盖不完整：{string.Join("；", parts)}（有效覆盖 {plan.AcceptedBytes} B，文件 {FileSize} B）";
    }

    /// <summary>
    /// 校验失败且失败原因能定位到具体区间（缺口/重复块）时，**只丢重复块、只补缺口**，
    /// 保留已经下好的 .tmp，避免整文件重下。
    /// <para/>返回 false 表示这种恢复不适用（开关关闭、大小未知、反复失败超上限），调用方退回整文件重下。
    /// <paramref name="retryMerge"/> 为 true 表示重复块已剔除、覆盖已齐，直接重跑合并即可，不必重下。
    /// </summary>
    internal bool TrySalvageCoverage(DownloadOptions options, MergeCoverageException ex, out bool retryMerge)
    {
        retryMerge = false;
        if (!options.RedownloadGapsOnVerifyFailure) return false;
        if (IsUnknownSize || FileSize <= 0) return false;

        lock (ChunksLock)
        {
            var plan = BuildCoveragePlan(Chunks);
            if (plan.Gaps.Count == 0 && plan.DuplicateBytes == 0) return false;

            // 1) 剔除重复分块：把它们的区间长度压到 0 并删掉 .tmp，
            //    既避免以后再被写进合并，也让进度账本回到真实值。
            foreach (var chunk in Chunks)
            {
                if (plan.Accepted.Contains(chunk)) continue;
                if (chunk.EffectiveDone(this) <= 0) continue;
                chunk.Superseded = true;
                if (!chunk.IsEnded) chunk.Phase = ChunkPhase.Canceled;
                chunk.SetRangeEnd(chunk.Start - 1);
                if (chunk.TempPath is not null)
                {
                    try { File.Delete(chunk.TempPath); } catch { }
                    chunk.TempPath = null;
                }
            }

            // 2) 进度回退到真实覆盖量（与 Reset 的账本口径一致，避免进度虚高）
            var covered = 0L;
            foreach (var chunk in Chunks) covered += chunk.EffectiveDone(this);
            var delta = covered - Interlocked.Read(ref DownloadDone);
            if (delta != 0)
            {
                Interlocked.Exchange(ref DownloadDone, covered);
                Interlocked.Add(ref BytesDownloaded, delta);
            }

            // 3) 已经没有缺口：重复块剔干净了，合并本身就能过
            if (plan.Gaps.Count == 0)
            {
                retryMerge = true;
                options.Log?.Invoke(
                    $"{LocalName}：剔除 {plan.DuplicateChunks} 个重复分块（{plan.DuplicateBytes} B），重试合并");
                return true;
            }

            // 4) 缺口反复出现说明账本不可信，别在这里无限打转
            if (_gapSalvageCount >= MaxGapSalvages) return false;
            _gapSalvageCount++;

            var source = Sources.FirstOrDefault(s => !s.IsFailed) ?? Sources.FirstOrDefault();
            if (source is null) return false;

            try { File.Delete(Request.LocalPath); } catch { }

            foreach (var (first, last) in plan.Gaps)
            {
                // 登记为「已取消、有未下载区间」的占位块：调度器的断点续传分支会直接认领它，
                // 续传点 = 区间起点，右端 = 区间终点
                var gap = new Chunk
                {
                    Start = first,
                    Source = source,
                    Phase = ChunkPhase.Canceled,
                    Done = 0,
                };
                gap.SetRangeEnd(last);
                Chunks.Add(gap);
            }

            options.LogWarn?.Invoke(ex,
                $"{LocalName}：校验失败但可定位区间，只补下缺口（{plan.Gaps.Count} 段 / " +
                $"{plan.Gaps.Sum(g => g.End - g.Start + 1)} B，保留已下载 {plan.AcceptedBytes} B，不整文件重下）");

            Interlocked.Exchange(ref _mergeEntered, 0);
            State = DownloadFileState.WaitingToDownload;
            retryMerge = false;
            return true;
        }
    }


    public void Fail(Exception? ex)
    {
        if (State >= DownloadFileState.Finished) return;
        if (ex is not null) _errors.Add(ex);
        State = DownloadFileState.Canceled;
        var errors = _errors.Concat(Sources.Where(s => s.Error is not null).Select(s => s.Error!)).ToList();
        FileFailed.Invoke(this, errors);
    }

    public void Finish()
    {
        if (State >= DownloadFileState.Finished) return;
        State = DownloadFileState.Finished;
        FileFinished.Invoke(this);
    }

    public void Cancel(DownloadOptions options)
    {
        if (State >= DownloadFileState.Finished) return;
        State = DownloadFileState.Canceled;
        lock (ChunksLock)
        {
            foreach (var chunk in Chunks) chunk.Phase = ChunkPhase.Canceled;
        }
    }

    public IReadOnlyList<Exception> CollectErrors() =>
        _errors.Concat(Sources.Where(s => s.Error is not null).Select(s => s.Error!)).ToList();

    public event Action<FileTask> FileFinished = _ => { };
    public event Action<FileTask, IReadOnlyList<Exception>> FileFailed = (_, _) => { };

    public void BindCallbacks(Action<FileTask> onFinished, Action<FileTask, IReadOnlyList<Exception>> onFailed)
    {
        FileFinished += onFinished;
        FileFailed += onFailed;
    }
}

/// <summary>带状态码的 HTTP 异常（便于引擎判断 4xx/5xx）。</summary>
public sealed class HttpStatusCodeException : HttpRequestException
{
    public HttpStatusCodeException(string message, int statusCode) : base(message)
    {
        StatusCode = statusCode;
    }

    public new int StatusCode { get; }
}

/// <summary>
/// 合并完成后校验不通过（哈希/大小不符）：数据本身有问题，与本地 I/O 无关，
/// 处理方式是整文件重下而非重试合并。
/// </summary>
internal class MergeVerifyException : Exception
{
    public MergeVerifyException(string message) : base(message) { }
}

/// <summary>
/// 校验失败的子类：失败原因能**定位到具体区间**（分块覆盖有缺口/重复），
/// 因此有机会「只丢重复块、只补缺口」，不必把已经下好的数据全部扔掉重下。
/// </summary>
internal sealed class MergeCoverageException : MergeVerifyException
{
    public MergeCoverageException(string message, IReadOnlyList<(long Start, long End)> gaps) : base(message)
    {
        Gaps = gaps;
    }

    /// <summary>没有任何分块负责的区间（闭区间）。</summary>
    public IReadOnlyList<(long Start, long End)> Gaps { get; }
}
