using System.Collections;
using System.Reflection;
using System.Net;
using Microsoft.Extensions.Logging.Abstractions;
using NetPeek.Collector.Sources;
using NetPeek.Shared.Protocol;
using Xunit;

namespace NetPeek.Collector.Tests;

/// <summary>直接验证真实 GetSnapshot 的基线消费，不启动 ETW，也不需要管理员权限。</summary>
public class EtwSnapshotBaselineTests
{
    [Theory]
    [InlineData(true, false)] // 仅连接级：暂停期间 UI 重连。
    [InlineData(false, true)] // 仅会话级：会话就绪后的首帧仍暂停。
    [InlineData(true, true)] // 两类基线同时待处理，不能提前消费其中任何一个。
    public void Paused_snapshots_preserve_baselines_until_first_resumed_frame(
        bool rateBaselinePending, bool sessionBaselinePending)
    {
        using var metadata = new ProcessMetadataCache();
        using var icons = new ProcessIconCache();
        using var source = CreateSource(metadata, icons, out var counter);
        SetField(counter, "LastDownloadTotal", 100L);
        SetField(counter, "LastUploadTotal", 100L);
        SetField(counter, "DownloadTotal", 700L);
        SetField(counter, "UploadTotal", 700L);
        SetField(source, "_sessionBaselinePending", sessionBaselinePending);
        source.Pause();
        if (rateBaselinePending)
        {
            source.ResetRateBaseline();
        }

        // 连续暂停帧必须保持累计 700、旧基准 100，且下载/上传及其合计均为 0。
        for (var frame = 0; frame < 3; frame++)
        {
            AssertFrame(source.GetSnapshot(), "paused", delta: 0, total: 700);
            Assert.Equal(100L, GetField<long>(counter, "LastDownloadTotal"));
            Assert.Equal(100L, GetField<long>(counter, "LastUploadTotal"));
        }

        source.Resume();
        // 原实现此处报 600：暂停帧提前清了标志，却没把 LastTotal 从 100 推进到 700。
        AssertFrame(source.GetSnapshot(), "ok", delta: 0, total: 700);
        Assert.Equal(700L, GetField<long>(counter, "LastDownloadTotal"));
        Assert.Equal(700L, GetField<long>(counter, "LastUploadTotal"));
        Assert.False(GetField<bool>(source, "_rateBaselinePending"));
        Assert.False(GetField<bool>(source, "_sessionBaselinePending"));

        SetField(counter, "DownloadTotal", 705L);
        SetField(counter, "UploadTotal", 705L);
        AssertFrame(source.GetSnapshot(), "ok", delta: 5, total: 705);
        AssertFrame(source.GetSnapshot(), "ok", delta: 0, total: 705);
    }

    /// <summary>
    /// 重传也必须按每帧增量报，不能直接把会话累计值透给界面。
    ///
    /// 背景：<c>RetransmitTotal</c> 是单调增长到进程结束的累计量，而检查栏里它和
    /// 「PID」「会话时长」这些累计语义的项并列显示，读者会当成「刚刚重传了这么多」。
    /// 修法是照下载/上传的基线相减加一个 <c>RetransmitBytes</c>；这里钉住三件事：
    /// 增量按帧相减、基线帧归零（否则把断开期间的重传一次性算进「这一秒」）、
    /// 累计值本身不受影响（会话总量仍可从 tooltip 拿）。
    /// </summary>
    [Fact]
    public void Retransmit_is_reported_as_a_per_frame_delta_not_the_running_total()
    {
        using var metadata = new ProcessMetadataCache();
        using var icons = new ProcessIconCache();
        using var source = CreateSource(metadata, icons, out var counter);

        SetField(counter, "DownloadTotal", 0L);
        SetField(counter, "UploadTotal", 0L);
        SetField(counter, "RetransmitTotal", 1000L);   // 会话已累计 1000 字节
        SetField(counter, "LastDownloadTotal", 0L);
        SetField(counter, "LastUploadTotal", 0L);
        SetField(counter, "LastRetransmitTotal", 1000L);

        // 第一帧：累计没动 → 增量 0（不是 1000）
        var f1 = source.GetSnapshot();
        Assert.Equal(0UL, OnlyProcess(f1).RetransmitBytes);
        Assert.Equal(1000UL, OnlyProcess(f1).RetransmitTotal);

        // 第二帧：又重传了 40 字节 → 增量 40，累计 1040
        SetField(counter, "RetransmitTotal", 1040L);
        var f2 = source.GetSnapshot();
        Assert.Equal(40UL, OnlyProcess(f2).RetransmitBytes);
        Assert.Equal(1040UL, OnlyProcess(f2).RetransmitTotal);

        // 第三帧：没再重传 → 增量归零，累计不变
        var f3 = source.GetSnapshot();
        Assert.Equal(0UL, OnlyProcess(f3).RetransmitBytes);
        Assert.Equal(1040UL, OnlyProcess(f3).RetransmitTotal);
    }

    /// <summary>
    /// 基线帧（重连后的第一帧）必须把重传增量也归零 —— 与下载/上传同一口径。
    /// 否则 UI 断开期间累积的重传会一次性显示成「这一秒重传了 N 字节」，
    /// 界面上是一跳而下的假尖峰。
    /// </summary>
    [Fact]
    public void Baseline_frame_reports_zero_retransmit_delta()
    {
        using var metadata = new ProcessMetadataCache();
        using var icons = new ProcessIconCache();
        using var source = CreateSource(metadata, icons, out var counter);

        SetField(counter, "DownloadTotal", 0L);
        SetField(counter, "UploadTotal", 0L);
        SetField(counter, "LastDownloadTotal", 0L);
        SetField(counter, "LastUploadTotal", 0L);
        SetField(counter, "LastRetransmitTotal", 0L);

        // 断开期间攒下 500 字节重传
        SetField(counter, "RetransmitTotal", 500L);
        source.ResetRateBaseline();

        var frame = source.GetSnapshot();
        Assert.Equal(0UL, OnlyProcess(frame).RetransmitBytes);
        Assert.Equal(500UL, OnlyProcess(frame).RetransmitTotal);   // 累计仍是 500，不丢
        Assert.Equal(500L, GetField<long>(counter, "LastRetransmitTotal")); // 基线已拉平
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unattributed_rebuilds_after_pause_and_resume_even_without_a_paused_snapshot(bool sampleWhilePaused)
    {
        using var metadata = new ProcessMetadataCache();
        using var icons = new ProcessIconCache();
        InterfaceCounters.Sample counters = new(100, 200, 1);
        using var source = new EtwSnapshotSource(NullLogger<EtwSnapshotSource>.Instance, metadata, icons,
            () => counters, () => []);
        Assert.False(source.GetSnapshot().UnattributedKnown);

        source.Pause();
        if (sampleWhilePaused)
        {
            counters = new(150, 260, 1);
            Assert.False(source.GetSnapshot().UnattributedKnown);
            counters = new(170, 290, 1);
            var paused = source.GetSnapshot();
            Assert.True(paused.UnattributedKnown);
            Assert.Equal(0UL, paused.UnattributedDownloadBytes);
        }
        source.Resume();
        counters = new(300, 500, 1);
        Assert.False(source.GetSnapshot().UnattributedKnown);

        source.Resume(); // A no-op does not invalidate the next interval.
        counters = new(310, 520, 1);
        var frame = source.GetSnapshot();
        Assert.True(frame.UnattributedKnown);
        Assert.Equal(10UL, frame.UnattributedDownloadBytes);
        Assert.Equal(20UL, frame.UnattributedUploadBytes);
    }

    [Fact]
    public void Pause_and_resume_during_the_interface_read_invalidates_the_in_flight_baseline()
    {
        using var metadata = new ProcessMetadataCache();
        using var icons = new ProcessIconCache();
        EtwSnapshotSource? self = null;
        var sample = 0;
        using var source = new EtwSnapshotSource(NullLogger<EtwSnapshotSource>.Instance, metadata, icons, () =>
        {
            if (++sample == 2)
            {
                self!.TogglePause();
                self.TogglePause();
            }
            return new InterfaceCounters.Sample(sample * 10, sample * 20, 1);
        }, () => []);
        self = source;

        Assert.False(source.GetSnapshot().UnattributedKnown); // Initial baseline
        Assert.False(source.GetSnapshot().UnattributedKnown); // Transition during read
        Assert.False(source.GetSnapshot().UnattributedKnown); // New baseline
        var frame = source.GetSnapshot();
        Assert.True(frame.UnattributedKnown);
        Assert.Equal(10UL, frame.UnattributedDownloadBytes);
        Assert.Equal(20UL, frame.UnattributedUploadBytes);
    }

    [Fact]
    public void Lifecycle_boundaries_keep_first_bytes_of_reused_pid_without_waiting_for_resolution()
    {
        using var resolverEntered = new ManualResetEventSlim();
        using var releaseResolver = new ManualResetEventSlim();
        using var metadata = new ProcessMetadataCache(null, _ =>
        {
            resolverEntered.Set();
            releaseResolver.Wait(TimeSpan.FromSeconds(10));
            return default;
        });
        using var icons = new ProcessIconCache();
        using var source = new EtwSnapshotSource(NullLogger<EtwSnapshotSource>.Instance, metadata, icons,
            () => null, () => []);
        source.GetSnapshot();

        const uint pid = 123456;
        var oldTime = DateTime.UtcNow.AddSeconds(-3);
        var newTime = oldTime.AddSeconds(2);
        var oldPeer = IPAddress.Parse("192.0.2.1");
        var newPeer = IPAddress.Parse("192.0.2.2");
        try
        {
            source.ApplyProcessStart(pid, "old.exe", oldTime, 1);
            Assert.True(resolverEntered.Wait(TimeSpan.FromSeconds(5)));
            source.Add((int)pid, 200, false, oldPeer, 443);
            source.AddRetransmit((int)pid, 40, oldPeer);
            Assert.Equal(200UL, OnlyProcess(source.GetSnapshot()).DownloadTotal);
            source.ApplyProcessStop(pid, oldTime.AddSeconds(1), 1);

            source.ApplyProcessStart(pid, "new.exe", newTime, 2);
            source.ApplyProcessStart(pid, "new.exe", newTime, 2, rundown: true);
            source.ApplyProcessStop(pid, newTime.AddTicks(1), 1); // Stale stop with a different key.
            source.Add((int)pid, 7, false, newPeer, 8443);
            source.Add((int)pid, 11, true, newPeer, 8443);
            source.AddRetransmit((int)pid, 3, newPeer);
            source.ApplyProcessStop(pid, newTime.AddTicks(2), 2);
            source.Add((int)pid, 100, false, oldPeer, 443); // No new Start: cannot identify these bytes.

            var row = OnlyProcess(source.GetSnapshot());
            Assert.Equal("new", row.Name);
            Assert.Equal(new DateTimeOffset(newTime).ToUnixTimeMilliseconds(), row.StartTimeUnixMs);
            Assert.Equal(7UL, row.DownloadBytes);
            Assert.Equal(7UL, row.DownloadTotal);
            Assert.Equal(11UL, row.UploadBytes);
            Assert.Equal(11UL, row.UploadTotal);
            Assert.Equal(3UL, row.RetransmitBytes);
            Assert.Equal(3UL, row.RetransmitTotal);
            Assert.Equal(newPeer.ToString(), row.TopRemoteIp);
            Assert.Equal(8443, row.TopRemotePort);
            Assert.Equal(0UL, OnlyProcess(source.GetSnapshot()).DownloadBytes);
        }
        finally
        {
            releaseResolver.Set();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reuse_releases_only_the_old_tail_and_matches_delayed_events_by_time(bool liveTableAhead)
    {
        using var metadata = new ProcessMetadataCache(null, _ => default);
        using var icons = new ProcessIconCache();
        const uint pid = 123456;
        var oldTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var stopTime = oldTime.AddSeconds(2);
        var newTime = oldTime.AddSeconds(3);
        var oldPeer = IPAddress.Parse("192.0.2.1");
        var newPeer = IPAddress.Parse("192.0.2.2");
        var live = new Dictionary<uint, (string Name, long StartTimeUtcFileTime)> { [pid] = ("old", oldTime.ToFileTimeUtc()) };
        using var source = new EtwSnapshotSource(NullLogger<EtwSnapshotSource>.Instance, metadata, icons,
            () => null, () => live);
        source.GetSnapshot();
        source.ApplyProcessStart(pid, "old.exe", oldTime, 1);
        source.Add((int)pid, 100, false, oldPeer, 443, oldTime);
        Assert.Equal(100UL, OnlyProcess(source.GetSnapshot()).DownloadBytes);
        source.Add((int)pid, 10, false, oldPeer, 443, oldTime.AddSeconds(1));
        source.Add((int)pid, 7, true, oldPeer, 443, oldTime.AddSeconds(1));
        source.AddRetransmit((int)pid, 3, oldPeer, oldTime.AddSeconds(1));
        source.ApplyProcessStop(pid, stopTime, 1);
        live[pid] = ("new", newTime.ToFileTimeUtc());
        if (!liveTableAhead)
        {
            source.ApplyProcessStart(pid, "new.exe", newTime, 2);
        }
        source.Add((int)pid, 5, false, oldPeer, 443, stopTime); // After the callback, on the old boundary.
        source.Add((int)pid, 500, false, oldPeer, 443, stopTime.AddTicks(1)); // Gap: neither instance.
        source.Add((int)pid, 600, false, oldPeer, 443, oldTime.AddTicks(-1)); // No earlier identity.

        var frame = source.GetSnapshot();
        var oldRow = OnlyProcess(frame);
        Assert.Equal("old", oldRow.Name);
        Assert.Equal(new DateTimeOffset(oldTime).ToUnixTimeMilliseconds(), oldRow.StartTimeUnixMs);
        Assert.Equal(15UL, oldRow.DownloadBytes);
        Assert.Equal(115UL, oldRow.DownloadTotal);
        Assert.Equal(7UL, oldRow.UploadBytes);
        Assert.Equal(3UL, oldRow.RetransmitBytes);
        Assert.Equal(15UL, frame.TotalDownloadBytes);
        Assert.Equal(7UL, frame.TotalUploadBytes);
        Assert.Empty(source.GetSnapshot().Processes); // Settled retirement is not an idle row.

        source.AddRetransmit((int)pid, 4, oldPeer, stopTime.AddTicks(-1));
        source.Add((int)pid, 12, true, newPeer, 8443, newTime);
        if (liveTableAhead)
        {
            source.ApplyProcessStart(pid, "new.exe", newTime.AddMilliseconds(1), 2); // Start notification trails kernel creation.
        }
        frame = source.GetSnapshot();
        Assert.Equal(2, frame.Processes.Count);
        oldRow = Assert.Single(frame.Processes, p => p.Name == "old");
        Assert.Equal(0UL, oldRow.DownloadBytes + oldRow.UploadBytes);
        Assert.Equal(4UL, oldRow.RetransmitBytes);
        Assert.Equal(7UL, oldRow.RetransmitTotal);
        var newRow = Assert.Single(frame.Processes, p => p.Name == "new");
        Assert.Equal(new DateTimeOffset(newTime).ToUnixTimeMilliseconds(), newRow.StartTimeUnixMs);
        Assert.Equal(0UL, newRow.DownloadTotal + newRow.RetransmitTotal);
        Assert.Equal(12UL, newRow.UploadBytes);
        Assert.Equal(newPeer.ToString(), newRow.TopRemoteIp);
        Assert.Equal(0UL, OnlyProcess(source.GetSnapshot()).UploadBytes);
    }

    [Fact]
    public void Start_during_live_table_read_does_not_settle_the_same_old_counter_twice()
    {
        using var metadata = new ProcessMetadataCache(null, _ => default);
        using var icons = new ProcessIconCache();
        const uint pid = 123456;
        var oldTime = DateTime.UtcNow.AddSeconds(-5);
        var newTime = oldTime.AddSeconds(3);
        var peer = IPAddress.Parse("192.0.2.1");
        Action? duringRead = null;
        using var source = new EtwSnapshotSource(NullLogger<EtwSnapshotSource>.Instance, metadata, icons,
            () => null, () =>
            {
                duringRead?.Invoke();
                return new() { [pid] = ("new", newTime.ToFileTimeUtc()) };
            });
        source.GetSnapshot();
        source.ApplyProcessStart(pid, "old.exe", oldTime, 1);
        source.Add((int)pid, 11, false, peer, 443, oldTime);
        duringRead = () =>
        {
            source.ApplyProcessStart(pid, "new.exe", newTime, 2);
            source.Add((int)pid, 7, false, peer, 443, oldTime.AddSeconds(1));
            source.Add((int)pid, 5, false, peer, 443, newTime);
            duringRead = null;
        };

        Assert.Equal(11UL, OnlyProcess(source.GetSnapshot()).DownloadBytes);
        var frame = source.GetSnapshot();
        Assert.Equal(12UL, frame.TotalDownloadBytes);
        Assert.Equal(7UL, Assert.Single(frame.Processes, p => p.Name == "old").DownloadBytes);
        Assert.Equal(5UL, OnlyProcess(source.GetSnapshot()).DownloadTotal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Paused_frames_defer_retired_tail_but_connection_baseline_drops_it(bool reconnect)
    {
        using var metadata = new ProcessMetadataCache(null, _ => default);
        using var icons = new ProcessIconCache();
        using var source = new EtwSnapshotSource(NullLogger<EtwSnapshotSource>.Instance, metadata, icons,
            () => null, () => []);
        const uint pid = 123456;
        var start = DateTime.UtcNow;
        var peer = IPAddress.Parse("192.0.2.1");
        source.GetSnapshot();
        source.ApplyProcessStart(pid, "old.exe", start, 1);
        source.Add((int)pid, 20, false, peer, 443, start);
        source.ApplyProcessStart(pid, "new.exe", start.AddSeconds(1), 2);
        if (reconnect)
        {
            source.ResetRateBaseline();
        }
        source.Pause();
        Assert.Empty(source.GetSnapshot().Processes);
        source.Resume();
        Assert.Equal(reconnect ? 0UL : 20UL, source.GetSnapshot().TotalDownloadBytes);
        Assert.Empty(source.GetSnapshot().Processes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_start_does_not_attach_mixed_bytes_to_either_instance(bool receiveStop)
    {
        using var metadata = new ProcessMetadataCache(null, _ => default);
        using var icons = new ProcessIconCache();
        const uint pid = 123456;
        var oldTime = DateTime.UtcNow.AddSeconds(-4);
        var newTime = oldTime.AddSeconds(3);
        var live = new Dictionary<uint, (string Name, long StartTimeUtcFileTime)>
        {
            [pid] = ("old", oldTime.ToFileTimeUtc()),
        };
        using var source = new EtwSnapshotSource(NullLogger<EtwSnapshotSource>.Instance, metadata, icons,
            () => null, () => live);
        source.GetSnapshot();
        var peer = IPAddress.Parse("192.0.2.2");
        source.ApplyProcessStart(pid, "old.exe", oldTime, 1);
        source.Add((int)pid, 200, false, peer, 443);
        Assert.Equal("old", OnlyProcess(source.GetSnapshot()).Name);
        if (receiveStop)
        {
            source.ApplyProcessStop(pid, oldTime.AddSeconds(1), 1);
        }

        live[pid] = ("new", newTime.ToFileTimeUtc()); // The new Start was lost.
        source.Add((int)pid, 60, false, peer, 443);
        source.AddRetransmit((int)pid, 8, peer);
        Assert.Empty(source.GetSnapshot().Processes);

        source.Add((int)pid, 4, false, peer, 443);
        var row = OnlyProcess(source.GetSnapshot());
        Assert.Equal("new", row.Name);
        Assert.Equal(4UL, row.DownloadBytes);
        Assert.Equal(4UL, row.DownloadTotal);
        Assert.Equal(0UL, row.RetransmitTotal);
    }

    private static ProcessTraffic OnlyProcess(TrafficSnapshot snap)
    {
        Assert.Single(snap.Processes);
        return snap.Processes[0];
    }

    private static EtwSnapshotSource CreateSource(
        ProcessMetadataCache metadata, ProcessIconCache icons, out object counter)
    {
        var source = new EtwSnapshotSource(NullLogger<EtwSnapshotSource>.Instance, metadata, icons,
            () => new InterfaceCounters.Sample(0, 0, 0), () => []);
        SetField(source, "_sessionBaselinePending", false);

        var counterType = typeof(EtwSnapshotSource).GetNestedType("ProcessCounter", BindingFlags.NonPublic)!;
        counter = Activator.CreateInstance(counterType, nonPublic: true)!;
        ((IDictionary)Field(source, "_counters").GetValue(source)!).Add(uint.MaxValue, counter);
        return source;
    }

    private static void AssertFrame(TrafficSnapshot snapshot, string status, ulong delta, ulong total)
    {
        Assert.Equal(status, snapshot.Status);
        var process = Assert.Single(snapshot.Processes);
        Assert.Equal(delta, process.DownloadBytes);
        Assert.Equal(delta, process.UploadBytes);
        Assert.Equal(total, process.DownloadTotal);
        Assert.Equal(total, process.UploadTotal);
        Assert.Equal(delta, snapshot.TotalDownloadBytes);
        Assert.Equal(delta, snapshot.TotalUploadBytes);
    }

    private static FieldInfo Field(object target, string name) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

    private static void SetField(object target, string name, object value) => Field(target, name).SetValue(target, value);

    private static T GetField<T>(object target, string name) => (T)Field(target, name).GetValue(target)!;
}
