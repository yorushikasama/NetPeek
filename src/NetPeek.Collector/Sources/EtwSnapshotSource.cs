using System.Collections.Concurrent;
using System.Net;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;
using NetPeek.Shared.Protocol;

namespace NetPeek.Collector.Sources;

/// <summary>
/// ETW 数据源：订阅内核网络事件，按进程聚合 TCP/UDP 收发字节。
///
/// 关键规则（见 docs/技术选型.md 第 1 节「归因口径的更正」）：
/// 1. **TCP 用四元组查系统连接表拿属主，不用事件头 PID**；UDP 直接用事件头 PID。
///    这条推翻了本文件早期的注释（那时写着「TraceEvent 已把 payload PID 写回
///    ProcessID」）—— 那是把 manifest-based provider 的结论套到了 class-based
///    parser 上：后者的 TCP/UDP 事件 payload 根本没有 PID 字段，
///    <c>data.ProcessID</c> 读的是 <c>EVENT_HEADER.ProcessId</c>，并不总是 socket 属主。
///    实测：外网 TCP 65,536 字节记到属主自己名下 **0 字节**（全落到不相干的进程上），
///    外网 UDP 163,840/163,840 全对，回环 TCP 786,432/786,432 全对。
///    细节与实测数据见 <see cref="TcpConnectionTable"/> 与 <see cref="CorrectTcpPid"/>。
/// 2. 忽略 "Protocol copied data on behalf of user"（Event ID 18，TcpIpTCPCopy / TcpIpTCPCopyIPV6），
///    它与 Data received 是同一批数据的两次观察，累加会导致下载量翻倍。
/// 3. 重传事件单独累计，不混入应用上传量。
/// 4. 回环流量（127.0.0.0/8、::1）不计入按进程归因，与 InterfaceCounters 的
///    「非回环接口」口径对齐，见 <c>IsLoopback</c>。
///
/// 进程身份键 = PID + 进程启动时间：每代独立计数，已退出的旧代只结算尚未发布的增量。
/// 归代使用 ETW 事件时间；系统进程表和句柄查询不在网络事件热路径。
/// </summary>
public sealed class EtwSnapshotSource : ISnapshotSource, IDisposable
{
    /// <summary>连续多少帧（约每秒一帧）无流量且进程已退出后，从字典移除该 PID。</summary>
    private const int PruneAfterSnapshots = 30;

    /// <summary>
    /// 无 UI 连接时的字典维护周期（毫秒）。剪枝只发生在 <see cref="GetSnapshot"/>（仅在有
    /// 客户端连着时被管道线程调用）；服务常驻而 UI 长时间不连时，ETW 回调仍不断为新 PID
    /// 建计数项而无人清理，字典会随「曾经收发过的 PID 总数」单调增长。这个低频定时器补上
    /// 那段真空：直接按进程存活性剪掉已退出的 PID（口径与 GetSnapshot 的 !Alive 剪枝一致）。
    /// </summary>
    private const int MaintenanceIntervalMs = 60_000;

    /// <summary>
    /// TCP 连接表快照的刷新周期（毫秒）。
    ///
    /// 1 秒的依据：<see cref="TcpConnectionTable"/> 的类注释里有本机实测数据 ——
    /// 单次全表枚举约 0.1 ms（约 400 条连接），每秒一次 CPU 占用约 0.01%，可忽略。
    /// 周期再长不会更省（那点开销本就无感），只会把「新建连接在首次快照前
    /// 查不到属主」的窗口拉长 —— 那段时间的流量会退回 header PID，也就是今天全错的状态。
    /// </summary>
    private const int ConnTableRefreshMs = 1_000;

    private const string SessionName = "NetPeek.Collector";

    private readonly ILogger<EtwSnapshotSource> _logger;
    private readonly ProcessMetadataCache _metadata;
    private readonly ProcessIconCache _icons;
    private readonly long _sessionStartedUnixMs;
    private readonly ConcurrentDictionary<uint, ProcessCounter> _counters = new();
    // 生命周期切换、事件归代和同时取样必须一致。锁内不读取系统进程表或图标。
    private readonly object _generationGate = new();
    private readonly Dictionary<uint, List<ProcessCounter>> _retired = new();
    private readonly Func<InterfaceCounters.Sample?> _readInterfaceSample;
    private readonly Func<Dictionary<uint, (string Name, long StartTimeUtcFileTime)>> _readLiveProcesses;

    // 已随 IconUpdates 下发过图标的路径。图标按路径缓存后终生不变，一条路径只发一次；
    // UI 重连时 CollectorService 调 ResetIconStream 清空，下一帧重发全量。
    // 只在快照线程（GetSnapshot）与连接切换间隙访问，二者严格串行。
    private readonly HashSet<string> _iconPathsSent = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 上次清理 <see cref="_iconPathsSent"/> 时图标缓存所处的代次。
    /// 图标缓存超过容量会整表清空（见 <see cref="ProcessIconCache.Generation"/>），
    /// 那时「已下发」的记录就作废了 —— 不清掉的话，那些路径再也不会重发图标，
    /// 界面上表现为「用久了图标一个个消失」。
    /// </summary>
    private int _iconGenerationSeen;

    /// <summary>ETW 会话的启动状态。见 <see cref="_state"/>。</summary>
    private enum SessionState
    {
        /// <summary>会话正在后台启动（含残留会话清理），还没开始收事件。</summary>
        Starting = 0,

        /// <summary>会话已就绪，正在收事件。</summary>
        Running = 1,

        /// <summary>启动失败或事件线程异常退出（通常是缺管理员权限）。</summary>
        Failed = 2,
    }

    private TraceEventSession? _session;
    private Thread? _processThread;
    private Thread? _startThread;

    /// <summary>
    /// 会话状态。启动线程写一次，快照线程每帧读；底层是 int，volatile 保证可见性。
    /// </summary>
    private volatile SessionState _state = SessionState.Starting;

    // 奇数为暂停；每次实际切换都递增，以同一次原子读取取得状态与区间版本。
    private long _pauseVersion;
    // 仅在 _pauseGate 内访问，单位与 _clock.GetTimestamp() 相同。
    private long _pauseStarted;
    private long _pausedTicks;
    private readonly TimeProvider _clock;
    private volatile bool _disposed;

    /// <summary>
    /// 下一帧是「基线帧」：只把 LastTotal 拉到当前值，不报速率。
    /// 由连接切换线程置位（ResetRateBaseline），只由快照线程消费 —— 见 GetSnapshot。
    /// </summary>
    private volatile bool _rateBaselinePending;

    /// <summary>
    /// 会话就绪后**第一帧**也要当基线帧处理。
    ///
    /// 为什么需要它（2026-09-21，在用户库里查到 2.32 GB 被记到一个分钟上）：
    /// 采集服务不运行时收不到任何 ETW 事件，但**进程的累计值并不归零** ——
    /// 服务重启后第一帧读到的，是从上一次退出到现在的全部增量。那一帧带着
    /// 「现在」的时间戳落库（history.rs 按帧时间戳决定分钟），于是整段停机期间的
    /// 流量被记到重启那一分钟上。
    /// 实测：用户库 09:00–09:48 连续 49 分钟无数据，09:49 突现 372 行 / 2.32 GB，
    /// 09:50 起回落到 22 行 / 5.9 MB。那 2.32 GB 是停机期间的真实流量，
    /// 却被记成「09:49 这一分钟产生的」，速率曲线上是一个假尖峰。
    ///
    /// 丢弃而不是补记：这段流量发生在服务没运行的时候，**无从知道它分布在哪几分钟**
    /// （可能是 09:12 的一波下载，也可能是均匀散布）。按重启时刻记是错的，
    /// 平摊到 49 个分钟也是编出来的分布。宁可少记一段，也不要往库里写假时间戳
    /// —— 历史屏的价值全在「什么时候用了多少」这个时间维上。
    ///
    /// 与 _rateBaselinePending 分开而不是复用：那个管「UI 换了一个客户端」（连接级），
    /// 这个管「采集端自己刚起来」（会话级）。两者时机不同，也可能同时成立
    /// （服务刚起来、UI 立刻连上）—— 复用会让其中一个被另一个提前消费掉。
    /// </summary>
    private volatile bool _sessionBaselinePending = true;

    /// <summary>
    /// 会话首帧被丢弃的存量，仅用于日志留痕（见 GetSnapshot 末尾）。
    /// 只在快照线程读写。丢的这段是真实流量，只是没有可靠的时间归属 ——
    /// 记一笔，事后对不上账时能查到去向，而不是让人怀疑是采集坏了。
    /// </summary>
    private long sessionBaselineDropped;
    private long sessionBaselineDroppedUp;

    // 暂停状态的读-改-写需原子完成，否则并发的 toggle 命令会互相抵消。
    private readonly object _pauseGate = new();

    // ETW 启动失败的自动重试：系统启动早期抢跑、其他分析工具占用内核会话等
    // 瞬时失败只需低频重试即可自愈，不必重启整个服务。
    private const int RetryIntervalMs = 30_000;
    // _retryTimer 由多个线程触碰：启动线程（StartSession 成功清 / 失败武装）、ETW 事件线程
    // （ProcessEvents 异常武装）、定时器回调线程（RetryStartSession 清）、Dispose 线程。
    // 全部经 _retryTimerGate 串行化 —— check-then-act 的武装若不加锁，两条路径竞争会各
    // new 一个 Timer、其中一个引用被覆盖，泄漏一个永不释放的内核定时器。
    private readonly object _retryTimerGate = new();
    private Timer? _retryTimer;

    // 会话生命周期锁：让 StartSession「查 _disposed + 认领 _session/事件线程」与 Dispose
    // 「置 _disposed + 读走并清空 _session」这两小段互斥。不加锁时二者能在「查到未 Dispose」
    // 与「赋值 _session」之间交错 —— Dispose 读到旧值走人，重试线程随后认领的会话与事件线程
    // 就成了没人停的孤儿（内核会话残留到下次启动清理）。建会话是慢操作，刻意留在锁外。
    private readonly object _sessionGate = new();

    // 无 UI 连接期间清理已退出 PID 的低频维护定时器（见 MaintenanceIntervalMs / PruneDeadCounters）。
    private Timer? _maintenanceTimer;

    // TCP 属主校正用的连接表快照（见 CorrectTcpPid）。读侧是 ETW 派发线程
    // （每秒几十万次），写侧是刷新定时器，所以用 volatile 换引用做整体替换：
    // 字典本身发布后只读，不再修改，读侧无需任何锁。
    private volatile Dictionary<TcpConnectionTable.ConnKey, uint>? _connTable;

    // 连接表快照是否成功刷新过。从未成功过时 _connTable 为 null，校正直接跳过
    // （照样退回 header PID），不为一个空表白花每事件一次字典查找。
    private volatile bool _connTableReady;

    private Timer? _connTableTimer;

    // EventsLost 是累计值且变化不频繁，无需每帧查询会话；缓存最近一次读数，按间隔刷新。
    private int _cachedEventsLost;
    private long _lastEventsLostReadMs;

    public bool IsPaused => (Volatile.Read(ref _pauseVersion) & 1) != 0;

    public void Pause() => SetPaused(true);

    public void Resume() => SetPaused(false);

    public bool TogglePause()
    {
        lock (_pauseGate)
        {
            return SetPausedLocked(!IsPaused);
        }
    }

    private void SetPaused(bool paused)
    {
        lock (_pauseGate)
        {
            SetPausedLocked(paused);
        }
    }

    /// <summary>调用方需持有 <see cref="_pauseGate"/>。返回设置后的暂停状态。</summary>
    private bool SetPausedLocked(bool paused)
    {
        if (IsPaused != paused)
        {
            var now = _clock.GetTimestamp();
            if (paused)
            {
                _pauseStarted = now;
            }
            else
            {
                _pausedTicks += now - _pauseStarted;
            }
            Interlocked.Increment(ref _pauseVersion);
            _logger.LogInformation(paused ? "监控已暂停" : "监控已恢复");
        }
        return paused;
    }

    public EtwSnapshotSource(ILogger<EtwSnapshotSource> logger, ProcessMetadataCache metadata, ProcessIconCache icons)
        : this(logger, metadata, icons, InterfaceCounters.Read, SystemProcessSnapshot.Read, startSession: true)
    {
    }

    internal EtwSnapshotSource(ILogger<EtwSnapshotSource> logger, ProcessMetadataCache metadata, ProcessIconCache icons,
        Func<InterfaceCounters.Sample?> readInterfaceSample,
        Func<Dictionary<uint, (string Name, long StartTimeUtcFileTime)>> readLiveProcesses, bool startSession = false,
        TimeProvider? clock = null)
    {
        _logger = logger;
        _metadata = metadata;
        _icons = icons;
        _readInterfaceSample = readInterfaceSample;
        _readLiveProcesses = readLiveProcesses;
        _clock = clock ?? TimeProvider.System;
        _sessionStartedUnixMs = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        if (!startSession)
        {
            _state = SessionState.Running;
            return;
        }

        // 会话启动放后台线程：EnableKernelProvider 与残留会话清理都是同步内核调用，
        // 实测合计 0.3–2.4 s（清理残留那次最慢）。放在构造函数里就是把这段时间挂在
        // DI 容器建 singleton 的路径上 —— Host.Run() 要等它，管道也就跟着晚开，
        // UI 在这期间连不上管道，表现成「刚启动那几秒卡住」。
        // 改成后台起：管道立刻开始监听，UI 马上连上并收到 Status="starting" 的帧，
        // 界面显示「正在启动采集」而不是干等。会话就绪后下一帧自动转 ok。
        _startThread = new Thread(StartSession)
        {
            IsBackground = true,
            Name = "NetPeek.ETW.Start",
        };
        _startThread.Start();

        // 无 UI 连接时也要给 _counters 剪枝（GetSnapshot 只在有客户端时才跑），否则常驻
        // 服务的字典会随曾收发过的 PID 数无界增长。低频、按存活性剪，见 MaintenanceIntervalMs。
        _maintenanceTimer = new Timer(_ => PruneDeadCounters(), null, MaintenanceIntervalMs, MaintenanceIntervalMs);

        // 连接表快照要先同步取一次再起定时器：定时器的首次触发是 1 秒后，
        // 那之前若已有 TCP 事件进来，校正会一直空转（退回 header PID）。
        RefreshConnTable();
        _connTableTimer = new Timer(_ => RefreshConnTable(), null, ConnTableRefreshMs, ConnTableRefreshMs);
    }

    /// <summary>
    /// 刷新 TCP 连接表快照。整体替换引用（读侧无锁），失败只记一次日志并保留上一版 ——
    /// 一次枚举失败不该让已经校准好的流量反过来退回 header PID。
    /// </summary>
    private void RefreshConnTable()
    {
        if (_disposed) return;
        try
        {
            var table = TcpConnectionTable.Read();
            if (table.Count == 0)
            {
                // 空表几乎总是「解析出了问题」而不是「真的没有连接」——本机任何时刻
                // 都有几十条 TCP 连接。保留上一版，别拿空表把校正能力整体关掉。
                if (!_connTableReady)
                {
                    _logger.LogWarning("TCP 连接表为空，TCP 属主校正暂不可用，将退回事件头 PID");
                }
                return;
            }
            _connTable = table;
            _connTableReady = true;
        }
        catch (Exception ex)
        {
            if (_connTableReady)
            {
                _logger.LogWarning(ex, "刷新 TCP 连接表失败，继续使用上一版快照");
            }
            else
            {
                _logger.LogWarning(ex, "首次读取 TCP 连接表失败，TCP 属主校正不可用");
            }
        }
    }

    /// <summary>
    /// 剪掉已退出进程的计数项。GetSnapshot 的每帧剪枝依赖「有客户端连着、每秒一帧」，
    /// UI 长时间不连时那条路径根本不跑；这里由维护定时器兜底，口径与之一致（只删已退出的
    /// PID）。存活性用一次 PROCESS_QUERY_LIMITED_INFORMATION 句柄判定（服务以 LocalSystem
    /// 运行，几乎能打开任何存活进程），不触碰 ProcessMetadataCache 的加锁状态，线程安全。
    /// PID 复用：句柄能开 = 该 PID 现在活着（可能是新进程），保留计数，交给 GetSnapshot 的
    /// 复用检测在下次连接时按启动时间重置。PID 0/4（Idle/System）不动。
    /// </summary>
    private void PruneDeadCounters()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            foreach (var entry in _counters)
            {
                if (entry.Key > 4 && !ProcessMetadataCache.IsProcessAlive(entry.Key))
                {
                    // 句柄检查期间可能已有同 PID 的新 Start；只删除被检查的计数对象。
                    lock (_generationGate)
                    {
                        _counters.TryRemove(entry);
                    }
                }
            }
            lock (_generationGate)
            {
                PruneRetired(discardPending: _rateBaselinePending || _sessionBaselinePending);
            }
        }
        catch (Exception ex)
        {
            // 维护是尽力而为，绝不能让定时器回调里的意外异常升级成进程级崩溃。
            _logger.LogWarning(ex, "计数字典维护剪枝异常");
        }
    }

    private static bool HasPending(ProcessCounter counter) => counter.DownloadTotal != counter.LastDownloadTotal
        || counter.UploadTotal != counter.LastUploadTotal || counter.RetransmitTotal != counter.LastRetransmitTotal;

    // 已结算的旧代保留一个维护周期接收迟到事件；无客户端时也按期回收。
    private void PruneRetired(bool discardPending = false)
    {
        var cutoff = Environment.TickCount64 - MaintenanceIntervalMs;
        foreach (var (pid, retired) in _retired)
        {
            retired.RemoveAll(counter => counter.RetiredAtMs <= cutoff && (discardPending || !HasPending(counter)));
            if (retired.Count == 0)
            {
                _retired.Remove(pid);
            }
        }
    }

    private void StartSession()
    {
        // 声明在 try 外，任一步失败时 catch 都能释放已创建的会话对象（否则内核会话残留）。
        TraceEventSession? session = null;
        try
        {
            // 服务异常退出后可能残留同名会话，不清理的话重启会因会话已存在而失败。
            var residual = TraceEventSession.GetActiveSession(SessionName);
            if (residual != null)
            {
                _logger.LogWarning("检测到残留 ETW 会话，正在停止：{Session}", SessionName);
                residual.Stop();
                residual.Dispose();
            }

            session = new TraceEventSession(SessionName);
            // NetworkTCPIP：收发字节的来源。Process：进程创建/退出事件，用来在「进程创建那一刻」
            // 就抓下身份（名字/路径/启动时间），覆盖那些几百毫秒就退出、事后再也查不到的短命进程
            // （见 ProcessMetadataCache 的身份表）。Process 事件量远小于网络事件，开销可忽略。
            session.EnableKernelProvider(
                KernelTraceEventParser.Keywords.NetworkTCPIP | KernelTraceEventParser.Keywords.Process);

            var parser = new KernelTraceEventParser(session.Source);
            // 进程生命周期：ProcessStart 是新建、ProcessDCStart 是会话启动时对「已在跑的进程」
            // 做的一次性全量枚举（rundown）—— 两者都喂进身份表；ProcessStop 标记退出、进入宽限期。
            parser.ProcessStart += OnProcessStart;
            parser.ProcessDCStart += OnProcessRundown;
            parser.ProcessStop += OnProcessStop;
            parser.TcpIpSend += OnTcpSend;
            parser.TcpIpRecv += OnTcpRecv;
            parser.UdpIpSend += OnUdpSend;
            parser.UdpIpRecv += OnUdpRecv;
            parser.UdpIpSendIPV6 += OnUdpSendV6;
            parser.UdpIpRecvIPV6 += OnUdpRecvV6;
            parser.TcpIpSendIPV6 += OnTcpSendV6;
            parser.TcpIpRecvIPV6 += OnTcpRecvV6;
            parser.TcpIpRetransmit += OnRetransmit;
            parser.TcpIpRetransmitIPV6 += OnRetransmitV6;
            // 刻意不订阅 TcpIpTCPCopy / TcpIpTCPCopyIPV6（Event ID 18），避免下载量翻倍。

            // 认领会话必须与 Dispose 的「置 _disposed + 读走 _session」互斥（见 _sessionGate）。
            // 建会话是慢操作（含残留清理，实测 0.3–2.4s），刻意放在锁外；只有这一小段进锁。
            bool adopted;
            lock (_sessionGate)
            {
                if (_disposed)
                {
                    adopted = false;
                }
                else
                {
                    _session = session;
                    _processThread = new Thread(() => ProcessEvents(session))
                    {
                        IsBackground = true,
                        Name = "NetPeek.ETW",
                    };
                    _processThread.Start();
                    _state = SessionState.Running;
                    adopted = true;
                }
            }

            if (!adopted)
            {
                // 建会话期间已 Dispose：这个会话没人会再去停 —— ETW 会话是内核对象，进程退出
                // 也不消失，会以残留会话留到下次启动（StartSession 开头那段清理正是为它准备的）。
                // 自己建的自己拆掉，别赋值也别起线程。
                session.Stop();
                session.Dispose();
                return;
            }

            ClearRetryTimer();
            _logger.LogInformation("ETW 会话已启动：{Session}", SessionName);
        }
        catch (Exception ex)
        {
            _state = SessionState.Failed;
            _logger.LogError(ex, "ETW 会话启动失败（需要管理员权限），{Seconds} 秒后重试。", RetryIntervalMs / 1000);
            // 释放本地引用而不是 _session：失败可能发生在赋值之前，那时 _session 还是 null，
            // 漏掉的就是刚 new 出来的这个内核会话（会残留到下次启动）。
            session?.Dispose();
            _session = null;

            // 一次性定时器：每次失败重新排程，成功后清掉。
            ArmRetryTimer();
        }
    }

    private void RetryStartSession()
    {
        ClearRetryTimer();

        if (_disposed || _state == SessionState.Running)
        {
            return;
        }

        _logger.LogInformation("重试启动 ETW 会话…");
        StartSession();
    }

    /// <summary>武装一次性自愈定时器。已 Dispose 或已有排程时不重复武装（check-then-act 须在锁内原子完成）。</summary>
    private void ArmRetryTimer()
    {
        lock (_retryTimerGate)
        {
            if (!_disposed && _retryTimer == null)
            {
                _retryTimer = new Timer(_ => RetryStartSession(), null, RetryIntervalMs, Timeout.Infinite);
            }
        }
    }

    /// <summary>停掉并清空自愈定时器。Timer 的无参 Dispose 不阻塞，可安全地在其自身回调（RetryStartSession）里调用。</summary>
    private void ClearRetryTimer()
    {
        lock (_retryTimerGate)
        {
            _retryTimer?.Dispose();
            _retryTimer = null;
        }
    }

    /// <summary>
    /// ETW 事件分发线程入口。session.Source.Process() 是长驻阻塞调用，正常情况下永不返回；
    /// 两条退出路径都必须走同一条自愈，否则采集会永久停摆却仍对外报「健康」。
    ///
    /// ① 抛异常：裸调时是线程级未捕获异常——直接崩掉整个服务进程，且日志无痕。这里兜住并留痕。
    /// ② **正常返回**：会话被外部停掉时（另一个 ETW 工具、logman、驱动介入）TraceEvent
    ///    只是结束分发循环，并不抛异常。若只在 catch 里处理，这条路径会静默退出：_state 仍是
    ///    Running、GetSnapshot 继续报 Status="ok" 与陈旧计数，而 IsActive 也为真（我们自己
    ///    那个句柄没被停），于是采集彻底死掉而界面显示一切正常，只能靠重启服务复活。
    ///    故失效处理放 finally，catch 只负责记日志——正常返回也要留痕（不挂异常，便于排障时
    ///    区分「被外部停掉」与「分发线程炸了」）。
    /// </summary>
    private void ProcessEvents(TraceEventSession session)
    {
        try
        {
            session.Source.Process();
            // 走到这里说明分发循环自己结束了（正常返回）。会话已不再产出事件，
            // 按失效处理并排程重建 —— 与抛异常路径同一条自愈。
            _logger.LogError("ETW 事件分发线程正常退出（会话可能被外部停止），采集已停止，{Seconds} 秒后重试。", RetryIntervalMs / 1000);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "ETW 事件线程异常退出，采集已停止，{Seconds} 秒后重试。", RetryIntervalMs / 1000);
        }
        finally
        {
            _state = SessionState.Failed;

            // 这个会话的分发线程已经结束，会话对象不可能再产出事件：显式停掉并释放。
            // 不这么做的话，下面的自愈重试会在 StartSession 里把 _session 覆写成新会话，
            // 结束的这个托管会话对象就再没人释放（内核会话靠残留清理兜底，托管句柄泄漏）。
            try { session.Stop(); } catch { /* 会话可能已被外部停掉 */ }
            try { session.Dispose(); } catch { /* 忽略释放失败 */ }
            // 仅当 _session 仍指向这个失效的会话时才清空：重试线程或 Dispose 可能已把
            // _session 换成新会话，CompareExchange 保证不误清别人的引用。
            Interlocked.CompareExchange(ref _session, null, session);

            // 武装自愈定时器：分发线程一旦结束（抛异常或正常返回——一个畸形事件、
            // 会话被外部停掉等），若不在这里重排程，采集会永久停到进程重启为止。
            // 与启动失败同一条自愈路径：新建会话、重开事件线程。已 Dispose 或已有排程时不重复武装。
            ArmRetryTimer();
        }
    }

    // 对端追踪：TCP 发送取目的端（daddr/dport）、接收取源端（saddr/sport）——
    // 「远端」永远是对面的那台机器。IPv6 事件类同名字段同理。
    //
    // **接收方向必须把字段名换过来用**（2026-10-19 修正）：ETW 的 TcpIp 事件里
    // daddr/saddr 是**包的**目的/源地址，不是「本机/对端」。对发送事件两者同向
    // （本机发往对端），对接收事件则相反 —— 包从对端来、落到本机。所以：
    //   · 发送：local = saddr, remote = daddr
    //   · 接收：local = daddr, remote = saddr
    // 旧实现两个方向都按 saddr=local 传，接收事件的四元组因此**本地/远端互换**，
    // 查连接表必然落空（表里存的是真实方向），所有下载流量都退回不可信的事件头 PID
    // —— 正好是这个类要修的问题，却在接收方向上原样留着。对端显示同理：
    // 旧实现把接收事件的 daddr（本机地址）当成「远端」显示在界面上。
    //
    // TCP 走 AddTcp（带四元组）：事件头 PID 对 TCP 不可信，要查连接表校正属主，
    // 见 CorrectTcpPid。UDP 走 Add：实测事件头 PID 对 UDP 是准确的，不必查表。
    private void OnTcpSend(TcpIpSendTraceData data)
    {
        var (local, lport, remote, rport) = TcpEndpoints(isUpload: true, data.saddr, data.sport, data.daddr, data.dport);
        AddTcp(data.ProcessID, data.size, isUpload: true, local, lport, remote, rport, data.TimeStamp);
    }

    private void OnTcpRecv(TcpIpTraceData data)
    {
        var (local, lport, remote, rport) = TcpEndpoints(isUpload: false, data.saddr, data.sport, data.daddr, data.dport);
        AddTcp(data.ProcessID, data.size, isUpload: false, local, lport, remote, rport, data.TimeStamp);
    }

    private void OnUdpSend(UdpIpTraceData data) => Add(data.ProcessID, data.size, isUpload: true, data.daddr, data.dport, data.TimeStamp);
    private void OnUdpRecv(UdpIpTraceData data) => Add(data.ProcessID, data.size, isUpload: false, data.saddr, data.sport, data.TimeStamp);
    // 注意：库把 IPv6 UDP 的类名拼成了 UpdIpV6TraceData（少了一个 d），这是 TraceEvent 3.2.6 的既有拼写。
    private void OnUdpSendV6(UpdIpV6TraceData data) => Add(data.ProcessID, data.size, isUpload: true, data.daddr, data.dport, data.TimeStamp);
    private void OnUdpRecvV6(UpdIpV6TraceData data) => Add(data.ProcessID, data.size, isUpload: false, data.saddr, data.sport, data.TimeStamp);
    private void OnTcpSendV6(TcpIpV6SendTraceData data)
    {
        var (local, lport, remote, rport) = TcpEndpoints(isUpload: true, data.saddr, data.sport, data.daddr, data.dport);
        AddTcp(data.ProcessID, data.size, isUpload: true, local, lport, remote, rport, data.TimeStamp);
    }

    private void OnTcpRecvV6(TcpIpV6TraceData data)
    {
        var (local, lport, remote, rport) = TcpEndpoints(isUpload: false, data.saddr, data.sport, data.daddr, data.dport);
        AddTcp(data.ProcessID, data.size, isUpload: false, local, lport, remote, rport, data.TimeStamp);
    }

    // 重传也是这条连接上的包，事件头 PID 与 Send 同样不可信；它带的正是完好的四元组，
    // 所以走与 Send 相同的校正。旧实现直接信 header PID，实测里那些被误记到
    // System/msedge 的 TCP 上传，其对应的重传同样会被记错人。
    private void OnRetransmit(TcpIpTraceData data)
    {
        var (local, lport, remote, rport) = TcpEndpoints(isUpload: true, data.saddr, data.sport, data.daddr, data.dport);
        AddRetransmit(CorrectTcpPid(data.ProcessID, local, lport, remote, rport), data.size, remote, data.TimeStamp);
    }

    private void OnRetransmitV6(TcpIpV6TraceData data)
    {
        var (local, lport, remote, rport) = TcpEndpoints(isUpload: true, data.saddr, data.sport, data.daddr, data.dport);
        AddRetransmit(CorrectTcpPid(data.ProcessID, local, lport, remote, rport), data.size, remote, data.TimeStamp);
    }

    /// <summary>
    /// 把 ETW 的 <c>saddr/sport/daddr/dport</c> 归一成「本地端点 + 远端端点」。
    ///
    /// 这四个字段的语义是**包的**源/目的，不是「本机/对端」（见 Windows SDK 的
    /// <c>TcpIp_TypeGroup1</c>：daddr = Destination IP、saddr = Source IP）：
    ///   · 发送事件：包从本机出发 → 源 = 本地、目的 = 远端；
    ///   · 接收事件：包从对端到来 → 源 = 远端、目的 = 本地。
    /// 所以接收方向必须把两者对调，否则连接表按真实方向建的键永远查不中 ——
    /// 所有下载流量都会退回不可信的事件头 PID，而「远端」还会显示成本机地址。
    ///
    /// 抽成 internal 纯函数是为了能被单测直接钉住：事件回调本身依赖 ETW 会话
    /// （需要管理员且不可复现），而**方向**恰好是这里最容易写反、症状又最隐蔽的一环。
    /// </summary>
    internal static (IPAddress Local, int LocalPort, IPAddress Remote, int RemotePort) TcpEndpoints(
        bool isUpload, IPAddress saddr, int sport, IPAddress daddr, int dport)
        => isUpload ? (saddr, sport, daddr, dport) : (daddr, dport, saddr, sport);

    private void OnProcessStart(ProcessTraceData data) =>
        ApplyProcessStart((uint)data.ProcessID, data.ImageFileName, data.TimeStamp, data.UniqueProcessKey);

    private void OnProcessRundown(ProcessTraceData data) =>
        ApplyProcessStart((uint)data.ProcessID, data.ImageFileName, data.TimeStamp, data.UniqueProcessKey, rundown: true);

    private void OnProcessStop(ProcessTraceData data) =>
        ApplyProcessStop((uint)data.ProcessID, data.TimeStamp, data.UniqueProcessKey);

    internal void ApplyProcessStart(uint pid, string image, DateTime eventTime, ulong processKey, bool rundown = false)
    {
        if (pid <= 4 || pid > int.MaxValue)
        {
            return;
        }

        var eventFileTime = eventTime.ToFileTimeUtc();
        var identity = new ProcessMetadataCache.EventIdentity(image, eventFileTime, processKey);
        lock (_generationGate)
        {
            if (_counters.TryGetValue(pid, out var current))
            {
                var currentStart = MatchStart(current);
                if (eventFileTime < currentStart
                    || (current.Identity is { } existing && processKey != 0 && existing.ProcessKey == processKey
                        && (rundown || eventFileTime == existing.EventFileTime))
                    || (current.Identity == null && currentStart != 0 && rundown))
                {
                    return; // 迟到的 Start 或同一实例的 rundown 不得切回旧代。
                }
                if (current.Identity == null && currentStart != 0 && current.StoppedAtFileTime == 0
                    && (eventFileTime == currentStart || eventFileTime <= current.LiveObservedAtFileTime))
                {
                    // 实时表在该 Start 通知之后仍看到这次创建，说明只是 ETW 追上了同一代。
                    current.Identity = identity;
                }
                else
                {
                    RetireCounter(pid, current, eventFileTime, explicitStart: true);
                    _counters[pid] = new ProcessCounter { Identity = identity };
                }
            }
            else
            {
                _counters[pid] = new ProcessCounter { Identity = identity };
            }
        }
        _metadata.EnqueueStart(pid, identity);
    }

    internal void ApplyProcessStop(uint pid, DateTime eventTime, ulong processKey)
    {
        if (pid <= 4 || pid > int.MaxValue)
        {
            return;
        }

        var eventFileTime = eventTime.ToFileTimeUtc();
        lock (_generationGate)
        {
            var current = _counters.GetOrAdd(pid, static _ => new ProcessCounter());
            if (IsMatchingStop(current, eventFileTime, processKey))
            {
                MarkStopped(current, eventFileTime);
            }
            else if (_retired.TryGetValue(pid, out var retired))
            {
                foreach (var old in retired)
                {
                    if (IsMatchingStop(old, eventFileTime, processKey))
                    {
                        MarkStopped(old, eventFileTime);
                        break;
                    }
                }
            }
        }
    }

    private static long MatchStart(ProcessCounter counter) => counter.ConfirmedStartTime != 0
        ? counter.ConfirmedStartTime
        : counter.Identity?.Resolved?.StartTimeUtcFileTime ?? counter.Identity?.EventFileTime ?? 0;

    private static bool IsMatchingStop(ProcessCounter counter, long at, ulong processKey) =>
        at >= (counter.Identity?.EventFileTime ?? MatchStart(counter))
        && (counter.EndBeforeFileTime == 0 || at < counter.EndBeforeFileTime)
        && (processKey == 0 || counter.Identity is not { ProcessKey: > 0 } identity || processKey == identity.ProcessKey);

    private static void MarkStopped(ProcessCounter counter, long at)
    {
        if (counter.StoppedAtFileTime == 0 || at < counter.StoppedAtFileTime)
        {
            counter.StoppedAtFileTime = at;
            if (counter.LatestTrafficFileTime > at)
            {
                DiscardPending(counter);
            }
        }
    }

    private void RetireCounter(uint pid, ProcessCounter counter, long endBefore, bool explicitStart)
    {
        counter.EndBeforeFileTime = endBefore;
        if (MatchStart(counter) is not (> 0) || MatchStart(counter) >= endBefore)
        {
            DiscardPending(counter);
            return; // 没有可发布的旧身份或可验证的生命区间。
        }

        if (counter.LatestTrafficFileTime >= endBefore || (!explicitStart && counter.UnstampedTraffic))
        {
            // 缺少边界期间可能混入了新实例的流量；不能拆分的旧尾量不猜归属。
            DiscardPending(counter);
        }
        counter.RetiredAtMs = Environment.TickCount64;
        if (!_retired.TryGetValue(pid, out var retired))
        {
            _retired.Add(pid, retired = []);
        }
        retired.Add(counter);
    }

    private static void DiscardPending(ProcessCounter counter)
    {
        counter.DownloadTotal = counter.LastDownloadTotal;
        counter.UploadTotal = counter.LastUploadTotal;
        counter.RetransmitTotal = counter.LastRetransmitTotal;
        counter.LatestTrafficFileTime = 0;
        counter.UnstampedTraffic = false;
        counter.DiscardVersion++;
        counter.EndpointWindow?.Clear();
        counter.TopBytes = 0;
        counter.TopPort = 0;
        counter.TopAddr = null;
    }

    // 调用方持有 _generationGate；未能证明是旧代的时间戳不能落入当前 PID。
    private ProcessCounter? GetTrafficCounter(uint pid, long at)
    {
        if (!_counters.TryGetValue(pid, out var counter))
        {
            // 维护可能刚删除已退出的当前代，但更早的已知代仍在宽限期内。
            if (_retired.TryGetValue(pid, out var retired)
                && at != 0 && at < retired[^1].EndBeforeFileTime)
            {
                return FindRetired(retired, at);
            }
            counter = new ProcessCounter { FirstObservedFileTime = at != 0 ? at : DateTime.UtcNow.ToFileTimeUtc() };
            _counters[pid] = counter;
        }

        if (at != 0 && at < MatchStart(counter))
        {
            return _retired.TryGetValue(pid, out var retired) ? FindRetired(retired, at) : null;
        }
        if (counter.StoppedAtFileTime != 0 && (at == 0 || at > counter.StoppedAtFileTime))
        {
            return null;
        }
        return counter;
    }

    private static ProcessCounter? FindRetired(List<ProcessCounter> retired, long at)
    {
        for (var i = retired.Count - 1; i >= 0; i--)
        {
            var old = retired[i];
            if (at >= MatchStart(old) && at < old.EndBeforeFileTime
                && (old.StoppedAtFileTime == 0 || at <= old.StoppedAtFileTime))
            {
                return old;
            }
        }
        return null;
    }

    private static void NoteTrafficTime(ProcessCounter counter, long at)
    {
        if (at == 0)
        {
            counter.UnstampedTraffic = true;
        }
        else
        {
            counter.LatestTrafficFileTime = Math.Max(at, counter.LatestTrafficFileTime);
            if (counter.FirstObservedFileTime == 0 || at < counter.FirstObservedFileTime)
            {
                counter.FirstObservedFileTime = at;
            }
        }
    }

    internal void Add(int pid, int size, bool isUpload, IPAddress remoteAddr, int remotePort, DateTime? eventTime = null)
    {
        if (IsPaused || pid <= 0 || size <= 0)
        {
            return;
        }

        // 回环流量不计入按进程归因（见 IsLoopback）。放在这里短路，是因为 TrackEndpoint
        // 也会把对端记成 127.0.0.1 —— 过滤若只挡字节计数，界面那一行仍会显示
        // 「正在与 127.0.0.1 通信」，等于没修。
        if (IsLoopback(remoteAddr))
        {
            return;
        }

        var at = eventTime?.ToFileTimeUtc() ?? 0;
        lock (_generationGate)
        {
            if (GetTrafficCounter((uint)pid, at) is not { } counter)
            {
                return;
            }
            NoteTrafficTime(counter, at);
            if (isUpload)
            {
                counter.UploadTotal += size;
            }
            else
            {
                counter.DownloadTotal += size;
            }
            TrackEndpoint(counter, remoteAddr, remotePort, size);
        }
    }

    /// <summary>
    /// TCP 事件的归因入口：先用四元组查连接表校正属主，再走 <see cref="Add"/> 累加。
    /// 「远端」取对面那台机器——发送事件的对端是 daddr/dport，接收事件的是 saddr/sport；
    /// 但**校正用键要本地与远端都传**，因为连接表是按双向四元组建的。
    /// </summary>
    private void AddTcp(int headerPid, int size, bool isUpload,
                        IPAddress localAddr, int localPort, IPAddress remoteAddr, int remotePort, DateTime eventTime)
    {
        if (IsPaused || size <= 0)
        {
            return;
        }
        Add(CorrectTcpPid(headerPid, localAddr, localPort, remoteAddr, remotePort), size, isUpload, remoteAddr, remotePort, eventTime);
    }

    /// <summary>
    /// 把 TCP 事件的属主从「事件头 PID」校正成「连接表里的真实属主」。
    ///
    /// 为什么要校正（2026-10-10 本机实测，见 <see cref="TcpConnectionTable"/> 类注释）：
    /// <c>data.ProcessID</c> 读的是 <c>EVENT_HEADER.ProcessId</c>，它**不总是 socket 属主**。
    /// 实测一个已知属主的进程发 65,536 字节外网 TCP，记到自己名下的字节是 **0**，
    /// 全部落到了 ZCode / System / msedge 名下；同批 UDP 则是 163,840/163,840 全对。
    /// 对照实验把同一套代码改测回环 TCP，786,432 字节全对 —— 说明这个字段是否可信
    /// 取决于事件由哪个线程发出（回环由应用线程自己发，外网由协议栈/工作线程发），
    /// 不是读错字段。没有这张表，按进程的下载流量会系统性地记到不相干的进程头上。
    ///
    /// 降级（用户拍板「保留原值」）：表未就绪、首次快照前的窗口、连接刚建立还没进表、
    /// 或四元组查不到时，一律**沿用事件头 PID**。这不是静默掩盖 —— 那本来就是当前行为，
    /// 且不可能更差；把流量丢进「未归因」反而会掩盖「表确实没覆盖到」这个事实。
    ///
    /// 只对 TCP 做：UDP 的事件头 PID 实测准确，查表纯属白付开销（UDP 表远大于 TCP 表）。
    /// </summary>
    private int CorrectTcpPid(int headerPid, IPAddress localAddr, int localPort,
                              IPAddress remoteAddr, int remotePort)
    {
        var table = _connTable;
        if (table is null || headerPid <= 0) return headerPid;

        // 端口缺失（内核没填）时查表必然落空，不必构造键。
        if (localPort <= 0 || remotePort <= 0 || localAddr is null || remoteAddr is null)
        {
            return headerPid;
        }

        var key = TcpConnectionTable.ConnKey.Create(localAddr, localPort, remoteAddr, remotePort);
        // TryGetValue 而非索引器：查不到是常态（新建连接的第一个包就在窗口里），
        // 走索引器会抛 KeyNotFoundException，在每秒几十万次的路径上不可接受。
        return table.TryGetValue(key, out var owner) && owner > 4 ? (int)owner : headerPid;
    }

    /// <summary>
    /// 对端热度窗口：每个快照周期一个窗口，窗口内按 IP 累计字节，纪录保持者即「对端」。
    /// 调用方持有 _generationGate。取样推进 WindowId，下一次事件到达时清表重计。
    /// IP 直接用 IPAddress 做字典键（避免每事件 ToString 分配）。
    /// </summary>
    private void TrackEndpoint(ProcessCounter counter, IPAddress? remoteAddr, int remotePort, int size)
    {
        if (remoteAddr == null || remotePort <= 0)
        {
            return;
        }

        var windowId = Volatile.Read(ref counter.WindowId);
        if (windowId != counter.LocalWindowId)
        {
            counter.EndpointWindow?.Clear();
            counter.TopBytes = 0;
            Volatile.Write(ref counter.TopPort, 0);
            Volatile.Write(ref counter.TopAddr, null);
            counter.LocalWindowId = windowId;
        }

        var window = counter.EndpointWindow ??= new Dictionary<IPAddress, long>();
        window.TryGetValue(remoteAddr, out var bytes);
        bytes += size;
        window[remoteAddr] = bytes;
        if (bytes > counter.TopBytes)
        {
            counter.TopBytes = bytes;
            Volatile.Write(ref counter.TopPort, remotePort);
            Volatile.Write(ref counter.TopAddr, remoteAddr);
        }
    }

    internal void AddRetransmit(int pid, int size, IPAddress remoteAddr, DateTime? eventTime = null)
    {
        if (IsPaused || pid <= 0 || size <= 0)
        {
            return;
        }

        // 与 Add 同一口径：重传也是这条连接上的字节，回环的不算（否则编译期的
        // 本地重传会被计成「网络重传」，污染重传率这个可靠性指标）。
        if (IsLoopback(remoteAddr))
        {
            return;
        }

        var at = eventTime?.ToFileTimeUtc() ?? 0;
        lock (_generationGate)
        {
            if (GetTrafficCounter((uint)pid, at) is { } counter)
            {
                NoteTrafficTime(counter, at);
                counter.RetransmitTotal += size;
            }
        }
    }

    /// <summary>
    /// 是否回环地址（IPv4 127.0.0.0/8、IPv6 ::1、IPv4-mapped ::ffff:127.0.0.1）。
    ///
    /// internal 而非 private：这条判定是「java 假流量」那个 bug 的修复点，必须有回归
    /// 覆盖（见 EtwLoopbackTests）。它不依赖 ETW 会话，纯函数，可以直接测。
    ///
    /// 为什么要过滤：ETW 内核网络事件**不区分**流量走的是物理网卡还是本机回环，
    /// 只要经过 TCP/IP 栈就报。于是 IDE↔编译守护进程、Maven↔IDE、本地代理↔上游
    /// 这些纯本机通信全都会被归因到进程头上，在界面上表现成「java 一直在传数据」
    /// —— 而它一个字节都没出网卡。实测本机：两个 JDK 进程（JPS 编译守护 + Maven）
    /// 名下**全部** socket 都是 127.0.0.1，却因为编译期 IPC 而在列表里显示流量。
    ///
    /// 与 <see cref="InterfaceCounters"/> 必须同口径：那边只统计「已连接且非回环」
    /// 的接口（见其注释），因为回环在接口计数里不计。若只在归因侧算回环，会得到
    /// 「进程合计 &gt; 接口增量」的恒定负差额 —— 被 ComputeUnattributed 钳到 0 之后，
    /// 「系统/未归因」就永远显示不出来，正好把这一栏废掉。两侧都排除，口径才自洽。
    ///
    /// 代价是「本地代理↔上游」这类流量不再出现（文档 §9 已列明此统计边界）。
    /// 但本地代理与外部通信时，出口那一段走的是物理网卡、归因到代理进程，
    /// 所以「谁在用网」这个核心问题上并不丢信息 —— 丢的只是本机自己跟自己的对话。
    /// </summary>
    internal static bool IsLoopback(IPAddress? addr)
    {
        if (addr == null)
        {
            return false;
        }

        // 不用 IPAddress.IsLoopbackAddress：TraceEvent 3.2.6 是 netstandard2.0 程序集，
        // 编译时 System.Net.IPAddress 会绑到那一版上，而 IsLoopbackAddress 是 .NET Core 3.0
        // 才加的，编译不过（实测 CS1061）。这里直接比字节，任何目标框架下都成立。
        //
        // 也不再用 GetAddressBytes() / MapToIPv4()：前者每次分配一个 byte[]，后者再
        // 分配一个 IPAddress —— 而这条判定在 ETW 派发线程上每秒跑几十万次（每个
        // 网络事件一次）。改成 span 写栈缓冲：零分配，语义不变。
        Span<byte> b = stackalloc byte[16];
        b.Clear();
        if (!addr.TryWriteBytes(b, out var written))
        {
            return false;
        }

        if (addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && written == 16)
        {
            // ::1 全是 0 只有末位 1；IPv4-mapped（::ffff:127.x，写成 10 个 0 + ff ff + v4）也在此族。
            var isV4Mapped = b[..10].IndexOfAnyExcept((byte)0) < 0
                && b[10] == 0xFF && b[11] == 0xFF;
            if (isV4Mapped)
            {
                return b[12] == 127;
            }

            for (var i = 0; i < 15; i++)
            {
                if (b[i] != 0) return false;
            }

            return b[15] == 1;
        }

        // IPv4 回环：127.0.0.0/8 整个网段，不只是 127.0.0.1。
        return written == 4 && b[0] == 127;
    }

    public TrafficSnapshot GetSnapshot() => GetSnapshot(out _);

    TrafficSnapshot ISnapshotSource.GetSnapshot(out long? activeTimestamp) => GetSnapshot(out activeTimestamp);

    private TrafficSnapshot GetSnapshot(out long? activeTimestamp)
    {
        long pauseVersion;
        lock (_pauseGate)
        {
            pauseVersion = _pauseVersion;
            var now = (pauseVersion & 1) != 0 ? _pauseStarted : _clock.GetTimestamp();
            activeTimestamp = now - _pausedTicks;
        }
        var paused = (pauseVersion & 1) != 0;
        // 基线标志本帧读一次。两个来源取「或」：连接级（UI 换客户端）与会话级
        // （采集端自己刚起来，累计值里含着停机期间的全部增量）。任一成立都要走基线，
        // 否则那一帧的增量就是个假尖峰。
        // 它只被「真正算速率」的那条分支消费（见下）：
        // starting / error 的早返回不消费（那时没有增量可言），paused 也不消费
        // （paused 不推进 LastTotal，若在那里清掉，恢复监控的第一帧仍会把
        // 暂停 + 断开期间攒下的存量当成速率报出去）。
        var baseline = _rateBaselinePending || _sessionBaselinePending;
        var state = _state;
        var snapshot = new TrafficSnapshot
        {
            TimestampUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            // starting 与 error 必须分开：会话在后台起（含残留清理，实测 0.3–2.4s），
            // 这段窗口里没有事件可报，但那不是故障。都报 error 会让 UI 在每次启动的
            // 头几秒稳定显示「服务异常 · 需管理员权限」——一句与事实相反的错误播报。
            Status = state switch
            {
                SessionState.Running => paused ? "paused" : "ok",
                SessionState.Starting => "starting",
                _ => "error",
            },
            EventsLost = (ulong)ReadEventsLost(),
            SessionStartedUnixMs = _sessionStartedUnixMs,
        };

        if (state != SessionState.Running)
        {
            // 空进程列表：starting 时还没有事件，error 时采集已停。
            return snapshot;
        }

        // 先取计数，再查实时启动时间。不能用 TTL 里的旧身份验证更晚收进计数器的字节。
        var captured = new List<(uint Pid, ProcessCounter Counter, long Down, long Up, long Retransmit, int DiscardVersion)>();
        lock (_generationGate)
        {
            foreach (var (pid, counter) in _counters)
            {
                Capture(pid, counter);
            }
            if (!paused)
            {
                foreach (var (pid, retired) in _retired)
                {
                    foreach (var counter in retired)
                    {
                        if (HasPending(counter))
                        {
                            Capture(pid, counter);
                        }
                    }
                }
                PruneRetired();
            }
        }
        void Capture(uint pid, ProcessCounter counter) => captured.Add((pid, counter,
            counter.DownloadTotal, counter.UploadTotal, counter.RetransmitTotal, counter.DiscardVersion));
        var liveObservedAt = !paused && captured.Count > 0 ? _clock.GetUtcNow().ToFileTime() : 0;
        var liveProcesses = liveObservedAt != 0 ? _readLiveProcesses() : null;
        var processes = new List<ProcessTraffic>(captured.Count);
        ulong totalDown = 0, totalUp = 0;
        Dictionary<string, string>? iconUpdates = null;

        // 图标缓存的整表清空（超出容量）会让「已下发」记录失效：清掉它，本帧自然重发。
        // 代次只在清空时变，稳态下就是一次 int 比较。
        var iconGeneration = _icons.Generation;
        if (iconGeneration != _iconGenerationSeen)
        {
            _iconGenerationSeen = iconGeneration;
            _iconPathsSent.Clear();
        }

        foreach (var (pid, counter, down, up, retransmit, discardVersion) in captured)
        {
            long downDelta = 0, upDelta = 0, retransmitDelta = 0;
            IPAddress? topAddr;
            int topPort;
            lock (_generationGate)
            {
                if (counter.DiscardVersion != discardVersion)
                {
                    continue; // 生命周期边界在读取实时表时到达，刚才取到的是无法拆分的混合流量。
                }
                if (paused && counter.EndBeforeFileTime != 0)
                {
                    continue;
                }
                if (!paused)
                {
                    if (!TryResolveCounter(pid, counter, liveProcesses, liveObservedAt, out var alive)
                        || counter.DiscardVersion != discardVersion)
                    {
                        continue;
                    }
                    var retired = counter.EndBeforeFileTime != 0;
                    if (baseline)
                    {
                        if (_sessionBaselinePending)
                        {
                            sessionBaselineDropped += Math.Max(0, down - counter.LastDownloadTotal);
                            sessionBaselineDroppedUp += Math.Max(0, up - counter.LastUploadTotal);
                        }
                    }
                    else
                    {
                        downDelta = down - counter.LastDownloadTotal;
                        upDelta = up - counter.LastUploadTotal;
                        retransmitDelta = retransmit - counter.LastRetransmitTotal;
                    }

                    counter.LastDownloadTotal = down;
                    counter.LastUploadTotal = up;
                    counter.LastRetransmitTotal = retransmit;
                    var hasDelta = downDelta != 0 || upDelta != 0 || retransmitDelta != 0;
                    if (retired && !hasDelta)
                    {
                        continue; // 退休实例只发布尚未结算的字节，基线帧直接拉平旧尾量。
                    }
                    if (!retired && !alive && !hasDelta)
                    {
                        if (++counter.StaleFrames >= PruneAfterSnapshots && !HasPending(counter))
                        {
                            _counters.TryRemove(new KeyValuePair<uint, ProcessCounter>(pid, counter));
                            continue;
                        }
                    }
                    else
                    {
                        counter.StaleFrames = 0;
                    }
                }

                // 与这次结算一起滚动各实例独立的对端窗口。
                topAddr = counter.TopAddr;
                topPort = counter.TopPort;
                counter.WindowId++;
            }

            // Start/rundown 也为尚未用网的进程记录边界，但不把这些进程推给 UI。
            if (down == 0 && up == 0 && retransmit == 0)
            {
                continue;
            }

            // 图标增量下发：路径首次出现时下发一次，之后不再重复；未下发过的帧不带
            // 任何图标数据，免得每秒把几十 KB 的 base64 沿管道搬四个来回。
            //
            // 提取是异步的（见 ProcessIconCache）：TryGetDataUrl 拿不到就说明后台还没
            // 提完，本帧跳过、下一帧再问。**必须等真正拿到才记进 _iconPathsSent** ——
            // 先标记再提取的话，未就绪的那一次就把路径永久标成「已发送」，这个图标
            // 再也不会下发，UI 上那一行就永远是首字母占位牌。
            if (!string.IsNullOrEmpty(counter.Path)
                && !_iconPathsSent.Contains(counter.Path)
                && _icons.TryGetDataUrl(counter.Path, out var icon))
            {
                _iconPathsSent.Add(counter.Path);
                if (icon.Length > 0)
                {
                    iconUpdates ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    iconUpdates[counter.Path] = icon;
                }
            }

            processes.Add(new ProcessTraffic
            {
                Pid = pid,
                Name = counter.Name,
                Path = counter.Path,
                IconBase64 = "", // 恒空：图标改由 IconUpdates 增量下发，见上
                StartTimeUnixMs = counter.StartTimeUtcFileTime > 0
                    ? (counter.StartTimeUtcFileTime - 116444736000000000) / 10000
                    : 0,
                DownloadBytes = (ulong)Math.Max(0, downDelta),
                UploadBytes = (ulong)Math.Max(0, upDelta),
                DownloadTotal = (ulong)down,
                UploadTotal = (ulong)up,
                RetransmitBytes = (ulong)Math.Max(0, retransmitDelta),
                RetransmitTotal = (ulong)retransmit,
                TopRemoteIp = topAddr?.ToString() ?? "",
                TopRemotePort = topPort > 0 ? (ushort)Math.Min(topPort, ushort.MaxValue) : (ushort)0,
            });

            totalDown += (ulong)Math.Max(0, downDelta);
            totalUp += (ulong)Math.Max(0, upDelta);
        }

        // 基线帧到此消费完毕，从下一帧起正常报速率。
        // 放在循环之后而不是开头：循环中途抛异常时标志仍然有效，
        // 下一帧还会再走一次基线，宁可多一帧 0 速率，也不要漏报一次假尖峰。
        // 暂停帧未推进 LastTotal，必须保留标志到恢复首帧；真正拉平存量后两个标志一起清。
        if (baseline && !paused)
        {
            _rateBaselinePending = false;
            _sessionBaselinePending = false;
        }

        // 会话第一帧的存量被丢弃时留一条痕（见 LogDroppedSessionBacklog）
        LogDroppedSessionBacklog();

        // 按累计流量降序，方便 UI 直接取 Top N。
        processes.Sort(static (a, b) =>
            (b.DownloadTotal + b.UploadTotal).CompareTo(a.DownloadTotal + a.UploadTotal));

        snapshot.TotalDownloadBytes = totalDown;
        snapshot.TotalUploadBytes = totalUp;
        snapshot.IconUpdates = iconUpdates; // null = 本帧没有新图标，序列化时省略
        snapshot.Processes = processes;

        // 「系统/未归因」= 接口增量 − 进程合计增量。**必须在 TotalDownload/UploadBytes
        // 赋值之后**：它要读这两个合计做减法（先调就会拿上一帧的合计，差一位）。
        // 传 baseline/paused：这条路径也要遵守基线与暂停语义，否则重连首帧会把断开
        // 期间的接口存量当成一帧未归因流量报出去（假尖峰），暂停时真实接口流量会以
        // 「系统/未归因」的名义冒出来 —— 与每进程速率路径同源的两个坑。
        ComputeUnattributed(snapshot, baseline, pauseVersion);

        return snapshot;
    }

    private bool TryResolveCounter(uint pid, ProcessCounter counter,
        Dictionary<uint, (string Name, long StartTimeUtcFileTime)>? liveProcesses, long liveObservedAt, out bool alive)
    {
        var identity = counter.Identity;
        var stoppedAt = counter.StoppedAtFileTime;
        var resolved = identity?.Resolved;
        var confirmed = counter.ConfirmedStartTime != 0
            ? counter.ConfirmedStartTime : resolved?.StartTimeUtcFileTime ?? 0;

        var liveMatches = false;
        if (counter.EndBeforeFileTime == 0 && liveProcesses != null && liveProcesses.TryGetValue(pid, out var live)
            && live.StartTimeUtcFileTime > 0)
        {
            var start = MatchStart(counter);
            var boundary = confirmed != 0 ? confirmed : identity?.EventFileTime
                ?? (stoppedAt != 0 ? stoppedAt : counter.FirstObservedFileTime);
            if (boundary != 0 && live.StartTimeUtcFileTime > boundary)
            {
                // 实时表比已派发的 ETW 事件更新。用新代实际创建时间封住旧代；
                // 仅保留没有混入边界之后流量的旧尾量。未知或混合的旧计数不输出。
                RetireCounter(pid, counter, live.StartTimeUtcFileTime, explicitStart: false);
                _counters.TryUpdate(pid, new ProcessCounter
                {
                    ConfirmedStartTime = live.StartTimeUtcFileTime,
                    StartTimeUtcFileTime = live.StartTimeUtcFileTime,
                    LiveObservedAtFileTime = liveObservedAt,
                    Name = live.Name,
                }, counter);
                if (start == 0)
                {
                    alive = false;
                    return false;
                }
            }
            else if (confirmed == 0 || live.StartTimeUtcFileTime == confirmed)
            {
                confirmed = live.StartTimeUtcFileTime;
                counter.LiveObservedAtFileTime = liveObservedAt;
                liveMatches = true;
                counter.Name = live.Name.Length > 0 ? live.Name : (identity?.Image ?? counter.Name);
            }
        }

        alive = counter.EndBeforeFileTime == 0 && stoppedAt == 0
            && (liveMatches || ((identity != null || confirmed != 0) && (liveProcesses == null || liveProcesses.Count == 0)));
        if (identity != null && counter.Name.Length == 0)
        {
            counter.Name = resolved is { Name.Length: > 0 } resolvedMeta ? resolvedMeta.Name : identity.Image;
        }
        else if (pid <= 4 && !liveMatches)
        {
            var meta = _metadata.Get(pid);
            alive = stoppedAt == 0 && meta.Alive;
            confirmed = meta.StartTimeUtcFileTime;
            counter.Name = meta.Name;
            counter.Path = meta.Path;
        }

        counter.ConfirmedStartTime = confirmed;
        if (counter.StartTimeUtcFileTime == 0)
        {
            // 首次发布后保持历史身份键不变，延迟解析只补路径。
            counter.StartTimeUtcFileTime = confirmed != 0 ? confirmed : identity?.EventFileTime ?? 0;
        }
        if (resolved is { Path.Length: > 0 } enriched && enriched.StartTimeUtcFileTime == confirmed)
        {
            counter.Path = enriched.Path;
        }
        return true;
    }

    /// <summary>
    /// 上一帧读到的接口累计计数，用来求增量。null = 还没读到过（首帧或上一帧失败）。
    /// 只在快照线程访问。
    /// </summary>
    private InterfaceCounters.Sample? _lastInterfaceSample;
    private long _lastInterfacePauseVersion;

    /// <summary>
    /// 算本帧「系统/未归因」流量 = 接口增量 − 已归因的进程合计。
    ///
    /// 必须用**增量**而不是接口累计值的绝对值：接口计数在接口重连/驱动重置后会归零，
    /// 累计值本身没有可比性；而且进程合计是增量，两者不同口径相减没有意义。
    ///
    /// 结果为负时钳到 0：接口增量小于进程合计是可能的 —— ETW 的 size 是网络栈口径，
    /// 而接口计数在不同栈层采样，两者本就不严格包含；再加上接口在帧间隙里断开重连
    /// 会让增量偏小。负的「未归因流量」是个没有意义的读数，显示出来只会让人以为坏了。
    /// 钳位而不是丢弃：正的差额（正常情形）照常给出。
    ///
    /// 连接/会话基线帧或跨暂停切换的区间只重建基准，不给读数。
    /// 没有切换的连续暂停帧保持零，恢复后首个完整的运行区间再计算差额。
    /// </summary>
    private void ComputeUnattributed(TrafficSnapshot snapshot, bool baseline, long pauseVersion)
    {
        var sample = _readInterfaceSample();
        if (sample is not { } now || Volatile.Read(ref _pauseVersion) != pauseVersion)
        {
            // 采样失败或切换发生在帧内，无法确定接口读数属于哪一侧，不能拿来做基准。
            _lastInterfaceSample = null;
            snapshot.UnattributedKnown = false;
            return;
        }

        var previous = _lastInterfaceSample;
        var previousPauseVersion = _lastInterfacePauseVersion;
        _lastInterfaceSample = now;
        _lastInterfacePauseVersion = pauseVersion;

        if (baseline || previousPauseVersion != pauseVersion || previous is not { } prev)
        {
            snapshot.UnattributedKnown = false;
            return;
        }

        if ((pauseVersion & 1) != 0)
        {
            snapshot.UnattributedKnown = true;
            return;
        }

        // 接口重连/计数器回绕会让 now < prev。此时的差值是垃圾数，这一帧直接不给读数
        //（UnattributedKnown=false，UI 显示破折号），下一帧以新基准重新计算。
        // 接口集合换过一遍（Generation 变了）同理：新进来的网卡带着开机以来的全部累计量，
        // 不拦的话会算出一个几 GB 的假「未归因」尖峰。
        if (now.Generation != prev.Generation || now.Received < prev.Received || now.Sent < prev.Sent)
        {
            snapshot.UnattributedKnown = false;
            return;
        }

        var downDelta = now.Received - prev.Received;
        var upDelta = now.Sent - prev.Sent;

        snapshot.UnattributedKnown = true;
        // 差额为负说明接口增量小于进程合计。这会发生，而且不是故障：
        // ETW 的 size 是网络栈口径的载荷字节，接口计数在另一层采样，两者不严格包含；
        // 接口在帧间隙里断开重连也会让增量偏小。钳到 0 —— 负的「未归因流量」
        // 是个没有意义的读数，显示出来只会让人以为坏了。
        snapshot.UnattributedDownloadBytes =
            (ulong)Math.Max(0, downDelta - (long)snapshot.TotalDownloadBytes);
        snapshot.UnattributedUploadBytes =
            (ulong)Math.Max(0, upDelta - (long)snapshot.TotalUploadBytes);
    }

    /// <summary>
    /// 会话第一帧的存量被丢弃时留一条痕。丢的是真实流量，只是不知道它发生在
    /// 哪几分钟；日志记下来，事后对不上账时能查到「是这一帧丢的」而不是猜。
    /// </summary>
    private void LogDroppedSessionBacklog()
    {
        if (sessionBaselineDropped <= 0 && sessionBaselineDroppedUp <= 0)
        {
            return;
        }

        _logger.LogInformation(
            "采集会话首帧：丢弃停机期间累积的 {Down} / {Up} 字节（发生在服务未运行期间，无可靠时间归属）",
            sessionBaselineDropped, sessionBaselineDroppedUp);
        sessionBaselineDropped = 0;
        sessionBaselineDroppedUp = 0;
    }

    /// <summary>UI 重连后清空已发记录，让下一帧 IconUpdates 重发全量图标。</summary>
    public void ResetIconStream() => _iconPathsSent.Clear();

    /// <summary>
    /// UI（重新）连接时调用：让下一帧「只记基线、不报速率」。
    ///
    /// 为什么非做不可：<c>DownloadBytes</c> 报的是「距上一帧的增量」，而
    /// <c>LastDownloadTotal</c> 只在快照线程推进 —— 也就是**只有 UI 连着时才推进**。
    /// UI 断开期间 ETW 事件照收、<c>DownloadTotal</c> 照涨，基线却冻在断开那一刻。
    /// 于是重连的第一帧会把「断开期间攒下的全部存量」当成 1 秒的速率报出去。
    ///
    /// 实测（本机，界面关掉一段时间后再连上）：
    ///   第 1 帧 下载 137.09 MB/s、上传 135.23 MB/s
    ///   第 2 帧 下载 10.70 KB/s
    /// 差 1.3 万倍。它会同时打坏三处：
    ///   · 实时带宽图的 y 轴量程取「窗内最大值」，被这个假尖峰顶到 150 MB/s
    ///     并锁死 60 秒，真实流量被压成绘图区 0.1% 高的贴底直线；
    ///   · 历史库按分钟累加每帧的 DownloadBytes/UploadBytes（history.rs），
    ///     这笔假增量会写进 30 天图与「近 24 小时」列；
    ///   · 网速提醒只看首帧速率（pipe.rs 的 check_rate_alerts），会误报一次
    ///     并吃掉 5 分钟冷却窗口，把真实告警压掉。
    ///
    /// 这里只置一个标志，不直接改 LastDownloadTotal —— 那两个字段的注释写明
    /// 「仅在快照线程访问」，跨线程写会和 GetSnapshot 的读-改-写打架。
    /// 交给快照线程在真正要算速率的那一帧消化，也让「在等待连接之前调用」是安全的：
    /// 基线是在连接之后的那一帧才取的，而不是调用本方法的那一刻。
    /// </summary>
    public void ResetRateBaseline() => _rateBaselinePending = true;

    private int ReadEventsLost()
    {
        // 仅快照线程调用（GetSnapshot 由管道服务端单客户端串行调用），无并发写。
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (now - _lastEventsLostReadMs < 5000)
        {
            return _cachedEventsLost;
        }

        var session = _session;
        if (session == null)
        {
            return 0;
        }

        try
        {
            var lost = session.EventsLost;
            var value = lost > 0 ? lost : 0;
            _cachedEventsLost = value;
            _lastEventsLostReadMs = now;
            return value;
        }
        catch
        {
            return 0;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        // 置位 + 读走会话/事件线程必须与 StartSession 的认领互斥（见 _sessionGate）：否则建会话
        // 期间的重试可能在本方法读空 _session 之后才认领，留下没人停的孤儿会话与事件线程。
        // 只有这一小段进锁；下面的 join / Stop / Dispose 是慢操作，放锁外用快照做。
        TraceEventSession? session;
        Thread? thread;
        lock (_sessionGate)
        {
            _disposed = true;
            session = _session;
            _session = null;
            thread = _processThread;
            _processThread = null;
        }
        _state = SessionState.Failed;

        // 维护定时器先停：无参 Dispose 不阻塞在途回调，但 _disposed 已置位使 PruneDeadCounters 立即返回。
        _maintenanceTimer?.Dispose();
        _maintenanceTimer = null;

        // 连接表刷新定时器同理；置 _disposed 后 RefreshConnTable 也不再重取快照。
        _connTableTimer?.Dispose();
        _connTableTimer = null;

        // 等启动线程收工。_disposed 已置位，它建完会在 _sessionGate 内自查（adopted=false）
        // 自行拆掉刚建的会话 —— 本方法读空 _session 与它认领已由锁串行化，不会漏拆。
        var starter = _startThread;
        _startThread = null;
        if (starter != null && starter.IsAlive && starter != Thread.CurrentThread)
        {
            starter.Join(TimeSpan.FromSeconds(3));
        }

        // _processThread（ETW 事件线程）异常退出时仍可能走 ArmRetryTimer；_disposed 已置位
        // 使其不再新建，ClearRetryTimer 与之串行化，保证不会有「刚清空又被武装」的漏网定时器。
        ClearRetryTimer();

        if (session != null)
        {
            try
            {
                session.Stop();
            }
            catch
            {
                // 会话可能已自行退出。
            }

            try
            {
                session.Dispose();
            }
            catch
            {
                // 忽略释放失败。
            }
        }

        if (thread != null && thread.IsAlive && thread != Thread.CurrentThread)
        {
            thread.Join(TimeSpan.FromSeconds(2));
        }

        _logger.LogInformation("ETW 会话已停止：{Session}", SessionName);
    }

    /// <summary>每个 PID 的累计计数与快照增量辅助状态。</summary>
    private sealed class ProcessCounter
    {
        public ProcessMetadataCache.EventIdentity? Identity;
        public long FirstObservedFileTime;
        public long StoppedAtFileTime;
        public long ConfirmedStartTime;
        public long LiveObservedAtFileTime;
        public long EndBeforeFileTime;
        public long RetiredAtMs;
        public long LatestTrafficFileTime;
        public bool UnstampedTraffic;
        public int DiscardVersion;

        // 计数、退役和快照基线在 _generationGate 内一并推进。
        public long DownloadTotal;
        public long UploadTotal;
        public long RetransmitTotal;
        public long LastDownloadTotal;
        public long LastUploadTotal;
        /// <summary>上一帧的重传累计值，用来算本帧重传增量（与上面两个同理）。</summary>
        public long LastRetransmitTotal;
        public long StartTimeUtcFileTime;
        public string Name = "";
        public string Path = "";
        public int StaleFrames;

        // 对端热度窗口（见 TrackEndpoint）：字典与 TopBytes/LocalWindowId 仅 ETW
        // 回调线程访问；TopAddr/TopPort/WindowId 跨线程，走 Volatile / Interlocked。
        public Dictionary<IPAddress, long>? EndpointWindow;
        public long TopBytes;
        public long LocalWindowId;
        public int TopPort;
        public IPAddress? TopAddr;
        public long WindowId;
    }
}
