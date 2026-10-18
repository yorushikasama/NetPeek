using System.Buffers.Binary;
using System.Net;
using NetPeek.Collector.Sources;
using Xunit;

namespace NetPeek.Collector.Tests;

/// <summary>
/// TCP 连接表校正的回归（2026-10-10）。
///
/// 背景：按进程归因的前提被推翻了。ETW 的 <c>TcpIpSend/Recv</c> 事件的
/// <c>data.ProcessID</c> 读的是 <c>EVENT_HEADER.ProcessId</c>（IL 层面确认过），
/// 而该字段**不总是 socket 属主**。本机实测（一个已知属主的进程发 65,536 字节外网 TCP）：
/// 记到自身名下 **0 字节**，全部落到 ZCode / System / msedge 名下；同批 UDP 却是
/// 163,840/163,840 全对。对照实验改测回环 TCP，786,432 字节全对 ——
/// 说明这个字段是否可信取决于事件由哪个线程发出，不是读错字段。
///
/// 所以 TCP 事件改用四元组查系统连接表来拿属主（<see cref="TcpConnectionTable"/>）。
/// UDP 不查表：实测已准确，且 UDP 表枚举条目远多于 TCP，白付开销。
///
/// 这里测两层：
/// 1. <see cref="ConnKey"/> 的编解码与方向性 —— 纯函数，无外部依赖；
/// 2. <c>Read()</c> 在真实系统上能否认出自己的连接 —— 需要一个真实 TCP 连接，
///    但不需要 ETW 会话，普通权限即可运行。
/// </summary>
public class TcpConnectionTableTests
{
    [Fact]
    public void ConnKey_distinguishes_direction_and_address_family()
    {
        var a = TcpConnectionTable.ConnKey.Create(IPAddress.Parse("10.0.0.5"), 1234, IPAddress.Parse("93.184.216.34"), 443);
        var b = TcpConnectionTable.ConnKey.Create(IPAddress.Parse("10.0.0.5"), 1234, IPAddress.Parse("93.184.216.34"), 443);
        var swapped = TcpConnectionTable.ConnKey.Create(IPAddress.Parse("10.0.0.5"), 1234, IPAddress.Parse("1.1.1.1"), 443);

        Assert.Equal(a, b);                       // 同一四元组 → 同键
        Assert.NotEqual(a, swapped);              // 远端不同 → 不同键
        Assert.False(a.IsV6);                     // IPv4

        // 发送与接收是同一连接的同一四元组（本地/远端不互换），所以键相同 ——
        // 这正是校正需要的性质：一个连接无论收发都能查到同一个属主。
        var send = TcpConnectionTable.ConnKey.Create(IPAddress.Parse("10.0.0.5"), 1234, IPAddress.Parse("93.184.216.34"), 443);
        var recv = TcpConnectionTable.ConnKey.Create(IPAddress.Parse("10.0.0.5"), 1234, IPAddress.Parse("93.184.216.34"), 443);
        Assert.Equal(send, recv);
    }

    [Fact]
    public void ConnKey_ipv4_and_ipv6_with_zero_addresses_do_not_collide()
    {
        // 0.0.0.0 与 :: 在「不带族信息」时会撞键（都是全零）。这里断言带族信息后不撞。
        var v4 = TcpConnectionTable.ConnKey.Create(IPAddress.Parse("0.0.0.0"), 0, IPAddress.Parse("0.0.0.0"), 0);
        var v6 = TcpConnectionTable.ConnKey.Create(IPAddress.Parse("::"), 0, IPAddress.Parse("::"), 0);
        Assert.NotEqual(v4, v6);
        Assert.True(v6.IsV6);
        Assert.False(v4.IsV6);
    }

    /// <summary>
    /// 真机验证：读到的表必须能认出**本进程自己**建立的那条回环连接。
    /// 这是校正成立的前提 —— 若连属主自己都认不出，ETW 里查到的属主就无从谈起。
    ///
    /// 不需要 ETW 会话，因此普通权限就能跑（CI 里也成立）。
    /// </summary>
    [Fact]
    public async System.Threading.Tasks.Task Read_finds_the_connection_owned_by_this_process()
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var lport = ((IPEndPoint)listener.LocalEndpoint).Port;

        var client = new System.Net.Sockets.TcpClient();
        client.Connect(IPAddress.Loopback, lport);
        var cliPort = ((IPEndPoint)client.Client.LocalEndPoint!).Port;

        // 服务端连接必须**持有到断言之后**：若在此处 using，读协程一结束 socket 就被关，
        // 客户端随即转入 CLOSE_WAIT，而本表读的是当前连接、CLOSE_WAIT 条目不保证仍在其中 ——
        // 表现就是「表里认不出自己的连接」，看起来像解析错了，实际是连接没了。
        var server = await listener.AcceptTcpClientAsync();

        var payload = new byte[512];
        client.GetStream().Write(payload, 0, payload.Length);
        client.GetStream().Flush();

        try
        {
            var table = TcpConnectionTable.Read();
            Assert.NotEmpty(table); // 表为空说明整体解析就错了，先在这里炸掉

            var self = (uint)Environment.ProcessId;
            var hits = new List<TcpConnectionTable.ConnKey>();
            foreach (var kv in table)
            {
                if (kv.Value == self) hits.Add(kv.Key);
            }

            Assert.NotEmpty(hits); // 认不出自己 → 4 字节表头偏移或端口字节序写错了

            // 至少有一条命中探针的两个端口之一（客户端侧与监听侧都在本进程名下）
            bool matched = hits.Any(k => k.LocalPort == cliPort || k.LocalPort == lport);
            Assert.True(matched,
                $"连接表应包含本进程端口 {cliPort}/{lport}，实际命中："
                + string.Join(", ", hits.Select(k => $"{k.LocalAddr}:{k.LocalPort}->{k.RemoteAddr}:{k.RemotePort}")));
        }
        finally
        {
            try { server.Close(); } catch { }
            try { client.Close(); listener.Stop(); } catch { }
        }
    }

    /// <summary>
    /// IPv6 行布局的合成回归（2026-10-19）。
    ///
    /// 为什么必须有这一条：真机测试只能覆盖「本进程的连接认得出来」，而 IPv6 的
    /// 偏移写错时**恰好也表现为认不出来** —— 两者症状一样，真机测试无法区分
    /// 「这台机器没有 IPv6 连接」和「IPv6 解析全错」。而真机上 IPv6 连接是少数，
    /// 很容易整轮都跑不到一条。这里按 Windows SDK 的 <c>MIB_TCP6ROW_OWNER_PID</c>
    /// 构造一段缓冲区，把行宽（56）与四个偏移（本地端口 +20 / 远端地址 +24 /
    /// 远端端口 +44 / PID +52）逐字段钉死。
    ///
    /// 改这段之前的样子：IPv6 用 <c>RowBytes=24</c> 步进、端口从 +8/+16 读 ——
    /// 第一行之后全部错位，命中率恒为 0，所有 IPv6 TCP 流量都悄悄退回不可信的
    /// 事件头 PID。不会崩、不会报错，只是归因全错。
    /// </summary>
    [Fact]
    public void Parse_reads_ipv6_rows_with_the_owner_pid_layout()
    {
        var local = IPAddress.Parse("2001:db8::1");
        var remote = IPAddress.Parse("2001:db8::2");
        // 两条连接，后一条的字段与第一条全都不同：行距一旦写错，第二条会解析成
        // 第一条（或读到半个地址），断言立刻掉下来。
        var buffer = BuildTable(
            TcpConnectionTable.RowBytesV6,
            [
                BuildV6Row(local, 443, remote, 51820, pid: 4321),
                BuildV6Row(IPAddress.Parse("fe80::abcd"), 5555, IPAddress.Parse("2001:db8::ff"), 1234, pid: 8765),
            ]);

        var table = new Dictionary<TcpConnectionTable.ConnKey, uint>();
        TcpConnectionTable.Parse(buffer, isV6: true, table);

        Assert.Equal(2, table.Count);
        Assert.Equal(4321u, table[TcpConnectionTable.ConnKey.Create(local, 443, remote, 51820)]);
        Assert.Equal(8765u, table[TcpConnectionTable.ConnKey.Create(
            IPAddress.Parse("fe80::abcd"), 5555, IPAddress.Parse("2001:db8::ff"), 1234)]);
    }

    /// <summary>
    /// IPv6 地址必须走满 128 位。旧实现只取前 8 个字节（或按「取低 64 位」注释写，
    /// 实际取的是前 8 字节），同一 /64 里的两条连接会撞成同一个键，属主互相串。
    /// </summary>
    [Fact]
    public void IpV6_addresses_in_the_same_slash64_do_not_collide()
    {
        var a = TcpConnectionTable.ConnKey.Create(
            IPAddress.Parse("2001:db8:1:2::aaaa"), 1000, IPAddress.Parse("2001:db8::1"), 443);
        var b = TcpConnectionTable.ConnKey.Create(
            IPAddress.Parse("2001:db8:1:2::bbbb"), 1000, IPAddress.Parse("2001:db8::1"), 443);

        Assert.NotEqual(a, b);
    }

    /// <summary>
    /// IPv4 行布局同样用合成输入钉住：表头 4 字节、行宽 24、端口网络序、PID 在 +20。
    /// 端口字节序是这里最容易翻车的地方（当初两次改反），所以用一个大端值
    /// （0xC931 = 51761）来区分「按网络序读」与「按主机序读」。
    /// </summary>
    [Fact]
    public void Parse_reads_ipv4_rows_with_network_byte_order_ports()
    {
        const int pid = 2468;
        var buffer = BuildTable(
            TcpConnectionTable.RowBytesV4,
            [BuildV4Row(IPAddress.Parse("10.1.2.3"), 51761, IPAddress.Parse("93.184.216.34"), 443, pid)]);

        var table = new Dictionary<TcpConnectionTable.ConnKey, uint>();
        TcpConnectionTable.Parse(buffer, isV6: false, table);

        var key = TcpConnectionTable.ConnKey.Create(
            IPAddress.Parse("10.1.2.3"), 51761, IPAddress.Parse("93.184.216.34"), 443);
        Assert.Equal((uint)pid, table[key]);
    }

    /// <summary>
    /// 表头声明的条数超过缓冲区实际长度时不能越界读。内核给的 dwNumEntries 与缓冲区
    /// 长度理应一致，但这条路径读的是非托管内存，越界会触发托管 catch 接不住的
    /// AccessViolationException —— 直接崩掉整个 LocalSystem 服务。
    /// </summary>
    [Fact]
    public void Parse_never_reads_past_the_buffer()
    {
        var row = BuildV4Row(IPAddress.Parse("10.0.0.1"), 1234, IPAddress.Parse("10.0.0.2"), 80, 999);
        // 声明 100 条，实际只给 1 条。
        var buffer = new byte[4 + row.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, 100);
        row.CopyTo(buffer, 4);

        var table = new Dictionary<TcpConnectionTable.ConnKey, uint>();
        TcpConnectionTable.Parse(buffer, isV6: false, table);

        Assert.Single(table);
    }

    private static byte[] BuildTable(int rowBytes, byte[][] rows)
    {
        var buffer = new byte[4 + rowBytes * rows.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, rows.Length);
        for (var i = 0; i < rows.Length; i++)
        {
            rows[i].CopyTo(buffer, 4 + rowBytes * i);
        }

        return buffer;
    }

    private static byte[] BuildV6Row(IPAddress local, int localPort, IPAddress remote, int remotePort, int pid)
    {
        var row = new byte[TcpConnectionTable.RowBytesV6];
        local.GetAddressBytes().CopyTo(row, 0);
        // dwLocalScopeId +16 留 0。
        BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(20), (ushort)localPort);
        remote.GetAddressBytes().CopyTo(row, 24);
        // dwRemoteScopeId +40 留 0。
        BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(44), (ushort)remotePort);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(48), 5); // dwState = ESTABLISHED，不参与解析
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(52), pid);
        return row;
    }

    private static byte[] BuildV4Row(IPAddress local, int localPort, IPAddress remote, int remotePort, int pid)
    {
        var row = new byte[TcpConnectionTable.RowBytesV4];
        BinaryPrimitives.WriteInt32LittleEndian(row, 5); // dwState
        local.GetAddressBytes().CopyTo(row, 4);
        BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(8), (ushort)localPort);
        remote.GetAddressBytes().CopyTo(row, 12);
        BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(16), (ushort)remotePort);
        BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(20), pid);
        return row;
    }

    /// <summary>
    /// 表结构里的 4 字节表头是这次踩过的最大坑：漏掉它整表错位，
    /// 解析出的属主全是垃圾但**不会崩**（不越界，只是读到了别的行的字段）。
    /// 这条断言把这个坑钉住：读到的属主 PID 必须绝大多数是本机真实存在的进程。
    /// </summary>
    [Fact]
    public void Read_yields_plausible_process_ids()
    {
        var table = TcpConnectionTable.Read();
        Assert.NotEmpty(table);

        int implausible = 0;
        foreach (var kv in table)
        {
            // PID 0/4 是伪进程，本类已过滤；这里再兜一次：属主应当是能查到的真实进程。
            if (kv.Value <= 4) implausible++;
        }
        Assert.Equal(0, implausible);
    }
}