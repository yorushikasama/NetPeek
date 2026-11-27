using System.Net.NetworkInformation;
using NetPeek.Collector.Sources;
using Xunit;

namespace NetPeek.Collector.Tests;

public class InterfaceCountersTests
{
    private sealed class Probe
    {
        public int Calls;
        public DateTime Now = new(2026, 11, 6, 0, 0, 0, DateTimeKind.Utc);
        public NetworkInterface[] Interfaces = [new TestInterface("a", 10)];

        public InterfaceCounters.Cache Create() =>
            new(() => { Calls++; return Interfaces; }, subscribe: false, clock: () => Now);
    }

    private sealed class TestInterface(string id, long received, OperationalStatus status = OperationalStatus.Up)
        : NetworkInterface
    {
        public override string Id => id;
        public override string Name => id;
        public override string Description => id;
        public override OperationalStatus OperationalStatus => status;
        public override NetworkInterfaceType NetworkInterfaceType => NetworkInterfaceType.Ethernet;
        public override IPInterfaceStatistics GetIPStatistics() => new TestStatistics(received);
    }

    private sealed class TestStatistics(long received) : IPInterfaceStatistics
    {
        public override long BytesReceived => received;
        public override long BytesSent => received * 2;
        public override long IncomingPacketsDiscarded => 0;
        public override long IncomingPacketsWithErrors => 0;
        public override long IncomingUnknownProtocolPackets => 0;
        public override long NonUnicastPacketsReceived => 0;
        public override long NonUnicastPacketsSent => 0;
        public override long OutgoingPacketsDiscarded => 0;
        public override long OutgoingPacketsWithErrors => 0;
        public override long OutputQueueLength => 0;
        public override long UnicastPacketsReceived => 0;
        public override long UnicastPacketsSent => 0;
    }

    [Fact]
    public void Enumerates_once_then_reuses_the_list()
    {
        var probe = new Probe();
        var cache = probe.Create();

        var first = cache.Read();
        for (var i = 0; i < 30; i++) Assert.Equal(first, cache.Read());

        Assert.NotNull(first);
        Assert.Equal(1, probe.Calls);
    }

    [Fact]
    public void Reordered_ids_keep_generation_but_use_fresh_objects()
    {
        var probe = new Probe { Interfaces = [new TestInterface("a", 10), new TestInterface("b", 20)] };
        var cache = probe.Create();
        var before = cache.Read()!.Value;

        probe.Interfaces = [new TestInterface("b", 23), new TestInterface("a", 12)];
        cache.Invalidate();
        var after = cache.Read()!.Value;

        Assert.Equal(2, probe.Calls);
        Assert.Equal(new InterfaceCounters.Sample(30, 60, before.Generation), before);
        Assert.Equal(new InterfaceCounters.Sample(35, 70, before.Generation), after);
    }

    [Fact]
    public void Fallback_refresh_uses_fresh_objects_without_changing_generation_for_the_same_ids()
    {
        var probe = new Probe();
        var cache = probe.Create();
        var before = cache.Read()!.Value;
        probe.Interfaces = [new TestInterface("a", 12)];

        probe.Now += TimeSpan.FromSeconds(59);
        Assert.Equal(before, cache.Read()!.Value);
        Assert.Equal(1, probe.Calls);

        probe.Now += TimeSpan.FromSeconds(1);
        Assert.Equal(new InterfaceCounters.Sample(12, 24, before.Generation), cache.Read()!.Value);
        Assert.Equal(2, probe.Calls);
    }

    [Fact]
    public void Only_counted_id_set_changes_bump_generation()
    {
        var probe = new Probe();
        var cache = probe.Create();
        var first = cache.Read()!.Value;

        probe.Interfaces = [new TestInterface("a", 12), new TestInterface("ignored", 900, OperationalStatus.Down)];
        cache.Invalidate();
        Assert.Equal(new InterfaceCounters.Sample(12, 24, first.Generation), cache.Read()!.Value);

        // Same number of counted interfaces, different ID.
        probe.Interfaces = [new TestInterface("a", 18, OperationalStatus.Down), new TestInterface("b", 40)];
        cache.Invalidate();
        Assert.Equal(new InterfaceCounters.Sample(40, 80, first.Generation + 1), cache.Read()!.Value);

        probe.Interfaces = [];
        cache.Invalidate();
        Assert.Equal(new InterfaceCounters.Sample(0, 0, first.Generation + 2), cache.Read()!.Value);
        cache.Invalidate();
        Assert.Equal(new InterfaceCounters.Sample(0, 0, first.Generation + 2), cache.Read()!.Value);
    }

    [Fact]
    public void Enumeration_failure_returns_null_and_retries_next_read()
    {
        var calls = 0;
        var cache = new InterfaceCounters.Cache(() =>
        {
            calls++;
            if (calls == 1) throw new NetworkInformationException(1);
            return [new TestInterface("a", 10)];
        }, subscribe: false);

        Assert.Null(cache.Read());
        Assert.NotNull(cache.Read());
        Assert.Equal(2, calls);
    }
}
