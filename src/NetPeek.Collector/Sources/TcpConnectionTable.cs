using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;

namespace NetPeek.Collector.Sources;

/// <summary>
/// 系统 TCP 连接表快照：把「本地/远端 端口对」映射到**属主进程 PID**。
///
/// 为什么需要它（这是按进程归因能成立的前提，2026-10-10 本机实测确认）：
/// ETW 的 <c>TcpIpSend/Recv</c> 事件里 <c>data.ProcessID</c> 读的是
/// <c>EVENT_HEADER.ProcessId</c>，而该字段**并不总是 socket 属主**——
/// 内核在协议栈线程/工作线程上打点时，事件头 PID 根本不是发起进程。
/// 实测（本机，一个已知属主的进程发 65,536 字节外网 TCP）：
///   · TCP：记到自身名下 **0 字节（0%）**，全部落到了 ZCode / System / msedge 名下；
///   · UDP：记到自身名下 163,840 / 163,840（**100%**），UDP 事件的 header PID 是准的。
///   · 对照实验：同代码改测**回环** TCP，786,432 字节**全部**正确归到自身。
/// 即：header PID 是否可信取决于该事件由哪个线程发出，不是字段读错
/// （IL 已确认 <c>ProcessID</c> getter 就是读 <c>EVENT_HEADER.ProcessId</c>）。
///
/// 本类提供校正手段：TCP 事件带四元组，查本表即可得到真正的属主 PID。
/// UDP 不查表——实测已准确，且 UDP 表枚举条目远多于 TCP，白付开销。
///
/// 表结构与「4 字节表头」的坑：<c>GetExtendedTcpTable</c> 返回的缓冲区
/// 开头是 <c>DWORD dwNumEntries</c>（4 字节），之后才是行数组。**漏掉这 4 字节**
/// 会让每一行错位，解析出的 <c>dwOwningPid</c> 全是垃圾（本机实测：漏偏移时
/// 首行 state 读出等于「表长度」这种一眼可见的荒谬值）。
///
/// 两种族**行宽不同**（2026-10-19 按 Windows SDK 的 tcpmib.h 逐字段核对，
/// 并用真机探针验证过解析结果，见 <see cref="RowBytesV4"/> / <see cref="RowBytesV6"/>）：
///   IPv4 <c>MIB_TCPROW_OWNER_PID</c>（24 字节）：
///     dwState +0, dwLocalAddr +4, dwLocalPort +8, dwRemoteAddr +12,
///     dwRemotePort +16, dwOwningPid +20
///   IPv6 <c>MIB_TCP6ROW_OWNER_PID</c>（56 字节）：
///     ucLocalAddr[16] +0, dwLocalScopeId +16, dwLocalPort +20,
///     ucRemoteAddr[16] +24, dwRemoteScopeId +40, dwRemotePort +44,
///     dwState +48, dwOwningPid +52
/// 此前 IPv6 分支套用了 IPv4 的行宽（24）与端口偏移（+8/+16），后果是：
/// 行距错位后读到的全是别的行的字段（**不会越界、不会崩**，只是命中率恒为 0），
/// 于是所有 IPv6 TCP 流量都退回不可信的事件头 PID —— 正是这个类要修的那个问题。
///
/// 地址编码：表里的地址是**网络序字节**，事件里的 <see cref="IPAddress"/> 是
/// 主机语义。两侧必须用同一套编码才能在字典里相等 —— 统一成「按字节顺序原样打包」
/// （IPv4 取前 4 字节，IPv6 取前 16 字节拼成 UInt128），与字节序无关。
/// 旧实现把 IPv4 按小端拼、IPv6 只取前 8 字节，两端一致时能对上，但 IPv6 的后 64 位
/// 被丢弃：同一台 /64 里的两条连接会撞成同一个键，属主互相串。
///
/// 开销（2026-10-10 本机实测，约 400 条连接）：单次全表枚举 **0.1 ms**，
/// 按 1 秒一次维护，CPU 占用约 0.01%，可忽略。
/// </summary>
internal static class TcpConnectionTable
{
    /// <summary>返回缓冲区开头的表头字节数（<c>DWORD dwNumEntries</c>）。</summary>
    internal const int TableHeaderBytes = 4;

    /// <summary><c>MIB_TCPROW_OWNER_PID</c> 的字节数：6 个 DWORD。</summary>
    internal const int RowBytesV4 = 24;

    /// <summary><c>MIB_TCP6ROW_OWNER_PID</c> 的字节数：两个 16 字节地址 + 6 个 DWORD。</summary>
    internal const int RowBytesV6 = 56;

    /// <summary>AF_INET / AF_INET6。</summary>
    private const int AfInet = 2;
    private const int AfInet6 = 23;

    /// <summary>TCP_TABLE_OWNER_PID_ALL：含所有连接状态，且带属主 PID 列。</summary>
    private const int TcpTableOwnerPidAll = 5;

    /// <summary>初始缓冲区。实测几百条连接约 8 KB，16 KB 起步绝大多数情况一次就够。</summary>
    private const int InitialBufferBytes = 16 * 1024;

    /// <summary>
    /// 缓冲区上限 2 MB。连接数暴增（几百条下载并发）时按需翻倍，
    /// 给上限是为了万一被反复打断也不无限分配——常驻服务里无边界重试等于内存泄漏。
    /// </summary>
    private const int MaxBufferBytes = 2 << 20;

    /// <summary>
    /// 一条连接的身份键。刻意用数值打包而不是字符串或元组：
    /// ETW 回调每秒要查几十万次，字典键必须是廉价等值的。
    /// IPv4 与 IPv6 分开编码（IPv4 的 u128 只用低 32 位），靠 <see cref="IsV6"/> 区分，
    /// 避免 IPv4 的 0.0.0.0 与 IPv6 的 :: 撞进同一个键。
    /// </summary>
    internal readonly record struct ConnKey(UInt128 LocalAddr, ushort LocalPort, UInt128 RemoteAddr, ushort RemotePort, bool IsV6)
    {
        /// <summary>
        /// 由事件里的地址与端口构造键。<paramref name="localAddr"/> / <paramref name="remoteAddr"/>
        /// 必须是「本地 vs 远端」的真实语义 —— 接收事件的方向由调用方先归一，见
        /// <c>EtwSnapshotSource.OnTcpRecv</c> 的说明。
        /// </summary>
        internal static ConnKey Create(IPAddress localAddr, int localPort, IPAddress remoteAddr, int remotePort)
        {
            var v6 = localAddr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6;
            return new ConnKey(
                Pack(localAddr),
                (ushort)localPort,
                Pack(remoteAddr),
                (ushort)remotePort,
                v6);
        }

        /// <summary>
        /// IPAddress → UInt128，按 <see cref="IPAddress.GetAddressBytes"/> 的**字节顺序**原样打包
        /// （首字节放最高位）。表侧与事件侧都用这一份实现，等值判定才是「同一个地址」。
        /// IPv4 占低 32 位；IPv6 用满 128 位（旧实现只取前 64 位，同 /64 的连接会撞键）。
        /// </summary>
        internal static UInt128 Pack(IPAddress addr)
        {
            // 栈缓冲而不是 GetAddressBytes()：这条路径在 ETW 派发线程上每个 TCP 事件
            // 走两次（本地 + 远端），GetAddressBytes 每次都新分配一个 byte[]，
            // 按每秒几万到几十万事件算是白扔的 GC 压力。
            Span<byte> b = stackalloc byte[16];
            b.Clear();
            if (!addr.TryWriteBytes(b, out var written))
            {
                return 0;
            }

            UInt128 v = 0;
            for (var i = 0; i < written; i++)
            {
                v = (v << 8) | b[i];
            }

            return v;
        }
    }

    /// <summary>
    /// 读取一次全量 TCP 连接表。返回「连接四元组 → 属主 PID」。
    ///
    /// 失败返回空字典（不是抛异常）：校正只是让归因更准，拿不到就退回
    /// header PID，绝不能因为一次枚举失败让整帧流量数据跟着失败。
    /// </summary>
    internal static Dictionary<ConnKey, uint> Read()
    {
        var result = new Dictionary<ConnKey, uint>(1024);
        ReadInto(result, AfInet, RowBytesV4, isV6: false);
        ReadInto(result, AfInet6, RowBytesV6, isV6: true);
        return result;
    }

    private static void ReadInto(Dictionary<ConnKey, uint> into, int ipVer, int rowBytes, bool isV6)
    {
        int size = 0;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            // 探测所需大小：第一次调用必然返回 ERROR_INSUFFICIENT_BUFFER(122)
            // 并把 size 填成所需字节数，这是这类 API 的常规握手，不是错误。
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, ipVer, TcpTableOwnerPidAll, 0);
            if (size <= 0) return;

            var cap = Math.Max(size + 16 * 1024, InitialBufferBytes);
            while (cap <= MaxBufferBytes)
            {
                buffer = Marshal.AllocHGlobal(cap);
                var err = GetExtendedTcpTable(buffer, ref cap, false, ipVer, TcpTableOwnerPidAll, 0);
                if (err != 0)
                {
                    // 连接数在这两次调用之间增长了，重试。仍失败就放弃这一族。
                    Marshal.FreeHGlobal(buffer);
                    buffer = IntPtr.Zero;
                    cap *= 2;
                    continue;
                }

                // 用 outBufLen（= 实际写入的字节数）而不是我们申请的 cap：
                // 缓冲区尾部是未初始化的，按 cap 解析会读到分配器里的垃圾。
                // 拷进托管数组再解析：本工程没开 unsafe，Span 包不了 IntPtr；
                // 数组走 ArrayPool，每秒一次、几 KB 的拷贝（≈ 微秒级）完全可忽略。
                var managed = System.Buffers.ArrayPool<byte>.Shared.Rent(cap);
                try
                {
                    Marshal.Copy(buffer, managed, 0, cap);
                    Parse(managed.AsSpan(0, cap), isV6, into);
                }
                finally
                {
                    System.Buffers.ArrayPool<byte>.Shared.Return(managed);
                }

                return;
            }
        }
        catch
        {
            // Marshal 分配失败等一般异常在此归零成「这一轮没有表」。
            // 注意：普通 catch 接不住 AccessViolationException，真正的越界防护在 Parse。
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>
    /// 按 <see cref="TableHeaderBytes"/> 跳过表头，逐行读出四元组与属主 PID。
    /// 行布局见类注释（两种族不同宽、偏移也不同）。
    ///
    /// 抽成 internal 是为了能被单测直接打一段构造出来的缓冲区：真机跑一次只能验证
    /// 「本进程的连接认得出来」，而**偏移写错**在 IPv6 上恰好表现为「认不出来」——
    /// 没有合成输入的回归，这个坑会以「IPv6 归因悄悄全错」的形式一直躺着。
    /// </summary>
    internal static void Parse(ReadOnlySpan<byte> buffer, bool isV6, Dictionary<ConnKey, uint> into)
    {
        if (buffer.Length <= TableHeaderBytes) return;

        var rowBytes = isV6 ? RowBytesV6 : RowBytesV4;
        var count = BinaryPrimitives.ReadInt32LittleEndian(buffer);
        if (count < 0) return;

        int portLocalOffset = isV6 ? 20 : 8;
        int portRemoteOffset = isV6 ? 44 : 16;
        int remoteAddrOffset = isV6 ? 24 : 12;
        int pidOffset = isV6 ? 52 : 20;

        // 同时按「表头声明的条数」与「缓冲区实际长度」双边界收口：声明值来自内核，
        // 但仍然不能拿它去越界读；而缓冲区长度是唯一能保证不触发 AV 的那条线。
        // 用 long 算声明长度：坏数据/构造输入下 count * rowBytes 会 int 溢出成负数，
        // 那样 Math.Min 会取到负数、end 变成极负值 —— 看起来安全，但别依赖巧合。
        var declared = (long)TableHeaderBytes + (long)count * rowBytes;
        var limit = (int)Math.Min(buffer.Length, declared);
        var offset = TableHeaderBytes;
        var end = limit - rowBytes;

        while (offset <= end)
        {
            // 端口以**网络序**存放：按主机序直读会得到交换过的值。2026-10-10 本机实测
            // 钉死了这一点：客户端实际端口 51753(0xCA31)，表里原样读出 10698(0x29CA)，
            // 交换字节正是 0xCA29。用 BinaryPrimitives 读大端即是「按网络序解释」，
            // 比手工移位更不容易写反。
            var localPort = BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(offset + portLocalOffset, 2));
            var remotePort = BinaryPrimitives.ReadUInt16BigEndian(buffer.Slice(offset + portRemoteOffset, 2));
            var pid = (uint)BinaryPrimitives.ReadInt32LittleEndian(buffer.Slice(offset + pidOffset, 4));

            // PID 0/4 是 Idle/System 伪进程，不是真实属主，收进来只会污染校正。
            if (pid > 4 && localPort != 0)
            {
                var localAddr = isV6
                    ? new IPAddress(buffer.Slice(offset, 16))
                    : new IPAddress(buffer.Slice(offset + 4, 4));
                var remoteAddr = isV6
                    ? new IPAddress(buffer.Slice(offset + remoteAddrOffset, 16))
                    : new IPAddress(buffer.Slice(offset + remoteAddrOffset, 4));

                var key = new ConnKey(
                    ConnKey.Pack(localAddr),
                    localPort,
                    ConnKey.Pack(remoteAddr),
                    remotePort,
                    isV6);

                // 同一四元组可能有多条（不同状态/不同 socket），取首个即可：
                // 属主 PID 对同一个四元组是一样的。
                if (!into.ContainsKey(key)) into[key] = pid;
            }

            offset += rowBytes;
        }
    }

    [DllImport("iphlpapi.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr tcpTable, ref int outBufLen, bool order, int ipVersion, int tcpTableClass, int reserved);
}
