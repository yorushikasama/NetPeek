using System.Diagnostics;
using System.IO;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace NetPeek.Installer;

/// sc.exe / net.exe 执行控制命令，关键安装阶段用 SCM 的数值状态确认结果。
/// 调用方持有管理员令牌（App 入口已保证），这里不再做权限检查。
internal static class Svc
{
    public static bool Exists(string name)
    {
        // sc query 对不存在的服务返回 1060，exit code 即判定依据
        return RunRaw("sc", $"query \"{name}\"").Code == 0;
    }

    /// 停止服务。「服务未启动」（net exit 2）不算失败——目标本来就是让它停下来。
    public static (bool Ok, string Output) Stop(string name)
    {
        var (_, output) = Run("net", $"stop \"{name}\"", ignoreExitCode: true);
        return (true, output);
    }

    public static (bool Ok, string Output) Delete(string name) => Run("sc", $"delete \"{name}\"", ignoreExitCode: true);

    /// binPath 必须让**注册表 ImagePath 值本身含引号**，否则是经典的 unquoted service path
    /// 提权漏洞：sc 命令行里外层引号会被 CommandLineToArgvW 消费掉，写进注册表的是带空格的
    /// 裸路径（Program Files 必然带空格）。服务以 LocalSystem 运行，SCM 会依次尝试
    /// C:\Program.exe → C:\Program Files\NetPeek\... —— 谁能在更靠前的路径段放 EXE 就拿到 SYSTEM。
    /// 解法：给 binPath 值再包一层转义引号 \"...\"，让 sc 解析后得到「带引号的路径」写入 ImagePath。
    public static (bool Ok, string Output) Create(string name, string binPath) =>
        Run("sc", $"create \"{name}\" binPath= \"\\\"{binPath}\\\"\" start= auto obj= LocalSystem DisplayName= \"{Defs.ServiceDisplayName}\"");

    public static (bool Ok, string Output) SetDescription(string name, string desc) =>
        Run("sc", $"description \"{name}\" \"{desc}\"");

    public static (bool Ok, string Output) Start(string name) => Run("sc", $"start \"{name}\"");

    internal enum State { Missing = 0, Stopped = 1, StartPending, StopPending, Running, ContinuePending, PausePending, Paused, DeletePending }

    public static State GetState(string name)
    {
        var manager = OpenSCManager(null, null, 1 /* SC_MANAGER_CONNECT */);
        if (manager == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var service = OpenService(manager, name, 4 /* SERVICE_QUERY_STATUS */);
            if (service == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == 1060) return State.Missing;
                if (error == 1072) return State.DeletePending;
                throw new Win32Exception(error);
            }
            try
            {
                if (!QueryServiceStatus(service, out var status)) throw new Win32Exception(Marshal.GetLastWin32Error());
                return (State)status.CurrentState;
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(manager); }
    }

    public static void StartRunning(string name) => VerifyStart(Start(name),
        () => WaitForState(() => GetState(name), State.Running, 15_000));

    internal static void VerifyStart((bool Ok, string Output) result, Func<bool> waitRunning)
    {
        if (!result.Ok) throw new InvalidOperationException("采集服务启动失败：" + result.Output);
        if (!waitRunning()) throw new InvalidOperationException("采集服务未在 15 秒内确认进入 RUNNING 状态。" + result.Output);
    }

    internal static bool WaitForState(Func<State> query, State target, int timeoutMs)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            var state = query();
            if (state == target || (target == State.Stopped && state == State.Missing)) return true;
            if (target == State.Running && state is State.Stopped or State.Missing) return false;
            if (timer.ElapsedMilliseconds >= timeoutMs) return false;
            Thread.Sleep((int)Math.Min(200, Math.Max(0, timeoutMs - timer.ElapsedMilliseconds)));
        } while (timer.ElapsedMilliseconds <= timeoutMs);
        return false;
    }

    public static void StopConfirmed(string name)
    {
        var state = GetState(name);
        if (state is State.Stopped or State.Missing) return;
        if (state == State.DeletePending)
        {
            WaitForDeletion(name);
            return;
        }
        var result = state == State.StopPending ? (true, "") : Run("sc", $"stop \"{name}\"");
        if (!WaitForState(() => GetState(name), State.Stopped, 15_000))
            throw new InvalidOperationException("未能确认采集服务停止：" + result.Item2);
    }

    public static void DeleteConfirmed(string name)
    {
        var state = GetState(name);
        if (state == State.Missing) return;
        if (state != State.DeletePending)
        {
            var result = RunRaw("sc", $"delete \"{name}\"");
            if (result.Code == 1060) return;
            if (result.Code is not (0 or 1072))
                throw new InvalidOperationException("移除采集服务失败：" + result.Output);
        }
        WaitForDeletion(name);
    }

    private static void WaitForDeletion(string name)
    {
        if (!WaitForState(() => GetState(name), State.Missing, 10_000))
            throw new InvalidOperationException("采集服务仍在等待删除，请关闭服务管理器后重试。");
    }

    public static void SetImagePath(string name, string commandLine)
    {
        var result = RunRaw("sc", ["config", name, "binPath=", commandLine]);
        if (result.Code != 0) throw new InvalidOperationException("更新采集服务路径失败：" + result.Output);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType, CurrentState, ControlsAccepted, Win32ExitCode, ServiceSpecificExitCode, CheckPoint, WaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr manager, string name, uint access);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);
    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr service);

    /// 故障自恢复：首次失败 60 秒后重启、二三次各 60 秒，24 小时无失败则重置计数。
    /// 采集端是监控工具的命根子，进程崩溃不该等人手动拉起。
    public static (bool Ok, string Output) Recover(string name) =>
        Run("sc", $"failure \"{name}\" reset= 86400 actions= restart/60000/restart/60000/restart/60000", ignoreExitCode: true);

    /// 等服务真正进入 STOPPED（或从 SCM 消失）。
    ///
    /// 为什么不能只靠固定 Sleep：sc delete 对仍在运行的服务只能「标记删除」，
    /// 服务真正退出之前，紧接着 sc create 同名服务会撞 1072
    /// （ERROR_SERVICE_MARKED_FOR_DELETE）；net stop 对卡在 STOP_PENDING 的服务
    /// 返回失败也不会等到底。轮询 sc query 直到出现 STOPPED（STOP_PENDING 里
    /// 没有 "STOPPED" 子串，不会误判）或确认服务已不存在。
    ///
    /// 「已不存在」只认 1060：其它退出码（权限等）意味着状态未知，宁可等满
    /// 超时让调用方报「停止超时」，也不误判成已停 —— 误判的下一步是 Create，
    /// 那个错误比「停止超时」难懂得多（二次复审 P3-5）。
    public static bool WaitStopped(string name, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var (code, output) = RunRaw("sc", $"query \"{name}\"");
            if (code == 1060) return true;                        // ERROR_SERVICE_DOES_NOT_EXIST：已停
            if (code == 0 && output.Contains("STOPPED")) return true; // RUNNING/START_PENDING 继续等
            Thread.Sleep(200);
        }
        return false;
    }

    private static (bool Ok, string Output) Run(string file, string arguments, bool ignoreExitCode = false)
    {
        var (code, output) = RunRaw(file, arguments);
        return (ignoreExitCode || code == 0, output);
    }

    /// 原始执行：返回真实退出码与合并输出，供需要区分「失败原因」的调用方（WaitStopped）。
    private static (int Code, string Output) RunRaw(string file, string arguments) =>
        RunProcess(new ProcessStartInfo(ResolveSystemExe(file), arguments));

    private static (int Code, string Output) RunRaw(string file, IEnumerable<string> arguments)
    {
        var psi = new ProcessStartInfo(ResolveSystemExe(file));
        foreach (var argument in arguments) psi.ArgumentList.Add(argument);
        return RunProcess(psi);
    }

    private static (int Code, string Output) RunProcess(ProcessStartInfo psi)
    {
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        using var p = Process.Start(psi)!;
        // 两个流必须并行读：顺序 ReadToEnd 是 .NET 明示的死锁模式 —— 若子进程先写满
        // stderr 的管道缓冲，本方法还挂在 stdout 的 ReadToEnd 上，两边互相等死。
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(30_000))
        {
            // 超时不留活口：sc/net 卡死时进程要收掉，否则每轮重试都在泄漏一个子进程。
            try { p.Kill(entireProcessTree: true); } catch { /* 已自行退出等场景忽略 */ }
            // 收尸后管道随即关闭，给读流任务两秒收尾：不把 faulted task 遗弃给
            // finalizer（那会被记为 unobserved exception）（二次复审 P3-3）。
            try { Task.WhenAll(outTask, errTask).Wait(2_000); } catch { /* 结果已不再需要 */ }
            return (-1, "命令 30 秒未返回，已强制终止");
        }
        var output = outTask.GetAwaiter().GetResult() + errTask.GetAwaiter().GetResult();
        return (p.ExitCode, output.Trim());
    }

    /// 裸名（sc / net）一律解析到 System32 绝对路径再启动。UseShellExecute=false 下用裸名，
    /// Windows 会按标准搜索顺序解析，而这个顺序把 setup.exe 自身所在目录与当前工作目录排在
    /// System32 之前——本进程持管理员令牌，攻击者只要在这两处放一个同名 sc.exe/net.exe 就能
    /// 提权执行（经典安装器二进制植入）。含路径分隔符的入参视为已限定，原样返回。
    private static string ResolveSystemExe(string file)
    {
        if (file.IndexOfAny(new[] { '\\', '/', ':' }) >= 0) return file;
        var name = file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file : file + ".exe";
        return Path.Combine(Environment.SystemDirectory, name);
    }
}
