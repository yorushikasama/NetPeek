using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace NetPeek.Installer;

/// 一次安装的全部步骤。UI 层逐步驱动（步骤打勾 + 进度条）；
/// --preview 模式复用同一份步骤列表但只走标题不执行动作。
internal sealed class InstallFlow
{
    public sealed record Step(string Title, Func<string> Run);

    public string InstallDir { get; }
    public bool DesktopShortcut { get; }

    public InstallFlow(string installDir, bool desktopShortcut = true)
    {
        InstallDir = installDir;
        DesktopShortcut = desktopShortcut;
    }

    /// 步骤按依赖排序：先清场（旧版/旧服务），再写文件（此时文件锁一定已释放），
    /// 然后是 WebView2 运行时（主程序没它起不来）、建服务、快捷方式、卸载键。
    /// 任何一步抛异常都中止安装并在 UI 报告原因（外加 Compensate 补偿清理）。
    public List<Step> BuildSteps() => new()
    {
        new("清理旧版本", RemoveLegacy),
        new("解压程序文件", WriteFiles),
        new("确保 WebView2 运行时", EnsureWebView2),
        new("安装并启动采集服务", SetupService),
        new("创建快捷方式", CreateShortcuts),
        new("登记卸载信息", WriteUninstallKey),
    };

    /// 安装目录防呆：拒绝盘根与系统目录本身，避免用户把「安装到」选成
    /// C:\Program Files 之类的一级目录后被 rd /s /q 误伤。
    ///
    /// 盘根判定不能只枚举 C:\：多盘机器把目录选成 D:\、E:\ 同样能通过校验，
    /// 而卸载器 SelfDelete 对「安装目录里的 setup.exe」会 rd /s /q 整个目录 ——
    /// 装在盘根等于授权它删整个盘。所以这里用 GetPathRoot 通用判定，任何盘根都拒。
    public static string ValidateDir(string dir)
    {
        var full = Path.GetFullPath(dir).TrimEnd('\\');

        // 拒绝 cmd/shell 元字符：卸载时 SelfDelete 会把安装目录拼进 cmd /c 字符串
        // （del/rd），路径含 & | ^ < > " % 会造成命令拆分/注入。合法安装路径不该有这些，
        // 直接在入口挡掉，从源头消除注入面。
        if (full.IndexOfAny(new[] { '&', '|', '^', '<', '>', '"', '%' }) >= 0)
            throw new InvalidOperationException("安装目录不能包含 & | ^ < > \" % 等特殊字符，请另选目录。");

        var root = Path.GetPathRoot(full)?.TrimEnd('\\');
        if (!string.IsNullOrEmpty(root) &&
            string.Equals(root, full, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能安装到盘根目录，请选择一个专用子目录。");

        // 特殊目录逐个取：ProgramFilesX86 在纯 64 位系统上返回空串，空串进
        // Path.GetFullPath 会抛 ArgumentException，把「允许安装」变成「一律拒绝」。
        var protectedRoots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            @"C:\",
            @"C:",
        }
        .Where(r => !string.IsNullOrWhiteSpace(r))
        .Select(r => Path.GetFullPath(r).TrimEnd('\\'));
        if (protectedRoots.Any(r => string.Equals(r, full, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("不能安装到该目录（系统目录或盘根），请选择一个专用子目录。");
        return full;
    }

    private string RemoveLegacy()
    {
        var notes = new List<string>();

        // 1) MSI 时代（WiX）：按 DisplayName 枚举出 ProductCode，静默卸载。
        //    upgradeCode 不能直接喂给 msiexec /x，必须找真正的 ProductCode。
        foreach (var code in FindMsiProductCodes(Defs.LegacyMsiDisplayName))
        {
            RunMsiexec($"/x {code} /qn /norestart");
            notes.Add("已卸载旧 MSI 版 " + code);
        }

        // 2) 主应用还在跑（覆盖安装/升级）：关窗口 → 等待 → 强杀（托盘常驻会让
        //    CloseMainWindow 只隐藏不退出，所以超时必须 Kill，否则文件写入撞锁）。
        KillApp(InstallDir, Defs.AppExeName, notes);

        // 3) 旧采集服务：停 + 删。此时 Collector 进程随服务退出，collector 目录解锁。
        if (Svc.Exists(Defs.ServiceName))
        {
            Svc.Stop(Defs.ServiceName);
            var del = Svc.Delete(Defs.ServiceName);
            // 等 STOPPED 而不是固定 Sleep：卡在 STOP_PENDING 的服务只被 sc delete
            // 标记删除，紧接着重建同名服务会撞 1072。等不到不在这里中止 —— 下面
            // SetupService 还有一次兜底，那里才把「等不到」升级为可操作的报错。
            if (!Svc.WaitStopped(Defs.ServiceName, 10_000))
                notes.Add("旧服务未在 10 秒内完全停止，重建同名服务可能失败（重启系统后可解）");
            notes.Add(del.Ok ? "已移除旧服务" : "旧服务移除返回非零（视为不存在）：" + del.Output);
        }
        return string.Join("；", notes.Count > 0 ? notes : ["没有发现旧版本"]);
    }

    private string WriteFiles()
    {
        Directory.CreateDirectory(InstallDir);
        // 建目录后立刻加固 ACL：采集服务以 LocalSystem 运行，其 EXE 落在这里。若安装目录
        // 落在非管理员可写的位置（ProgramData / Public 等），标准用户就能覆盖 collector EXE
        // 或在旁边放劫持 DLL，从而提权到 SYSTEM。这里断掉继承、显式收权（SYSTEM/管理员完全控制，
        // Users 只读+执行），使 EXE 即便装在宽松父目录下也不可被普通用户写入。
        try
        {
            HardenDirAcl(InstallDir);
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException
                                       or IOException or PrivilegeNotHeldException)
        {
            // 系统原文是英文的 Win32 文案，单独看不出是哪一步；包一层上下文，原文留在 InnerException 进日志
            throw new InvalidOperationException(
                "无法设置安装目录的访问权限（" + InstallDir + "）。请换一个本机 NTFS 磁盘上的目录后重试。", ex);
        }
        // 采集器 EXE 以 LocalSystem 运行，其所在目录里任何残留 DLL 都可能被旁路加载提权。
        // HardenDirAcl 只收紧权限、不会移除已存在的文件，所以这里把采集器子目录清空重建，
        // 杜绝「安装前预植入恶意 DLL、加固后反被锁在原地一起放行给 SYSTEM 加载」。
        var collectorDir = Path.Combine(InstallDir, Defs.CollectorRelDir);
        if (Directory.Exists(collectorDir))
            Directory.Delete(collectorDir, recursive: true);
        Directory.CreateDirectory(collectorDir);
        File.WriteAllBytes(Path.Combine(InstallDir, Defs.AppExeName), Payload.Read(Payload.AppResource));
        File.WriteAllBytes(Path.Combine(InstallDir, Defs.CollectorExeRelPath), Payload.Read(Payload.CollectorResource));

        // 卸载器自复制：UninstallString 与开始菜单「卸载」快捷方式都指向
        // 安装目录里的这份。NSIS/Inno 都会把卸载器装进 $INSTDIR——漏了这步，
        // 控制面板点卸载就是对一个不存在的文件报错（对照业界标准查出的缺口）。
        // 正在运行的 exe 可读共享，Copy 源自 Downloads 也没问题。
        // 前置条件：运行的必须是单文件 bundle（Preflight 已挡构建树产物）——
        // 这里只拷 exe，托管体留在旁边 dll 里的产物拷出去就是个空壳。
        var self = Environment.ProcessPath;
        if (self is not null && !string.Equals(
                Path.GetFullPath(self), Path.Combine(InstallDir, Defs.SetupExeName),
                StringComparison.OrdinalIgnoreCase))
        {
            File.Copy(self, Path.Combine(InstallDir, Defs.SetupExeName), overwrite: true);
        }
        return InstallDir;
    }

    /// WebView2 运行时保障（对照微软官方分发文档实现的 downloadBootstrapper 等效流程）：
    /// 已装则秒过；缺失则下载官方引导器静默安装。Tauri 自研安装器不实现这步
    /// 等效于官方标注不推荐的 skip 模式，精简系统上主程序会白窗闪退。
    private string EnsureWebView2()
    {
        var installed = WebView2Runtime.FindVersion();
        if (installed is not null) return "已存在 " + installed;

        // 引导器落到已加固的安装目录（HardenDirAcl 已保证普通用户不可写），而不是
        // 世界可写的 %TEMP% —— 从 %TEMP% 提权执行 EXE 会招致 DLL 劫持（旁路加载同目录恶意 DLL）。
        WebView2Runtime.InstallViaBootstrapper(InstallDir);
        var now = WebView2Runtime.FindVersion();
        return now is null
            ? "引导器执行完毕但未检出运行时（主程序可能需要重启后再开）"
            : "已自动安装 " + now;
    }

    private string SetupService()
    {
        var bin = Path.Combine(InstallDir, Defs.CollectorExeRelPath);

        // 双保险：上面 RemoveLegacy 已删过，这里再查一次——目录选择变化等场景下
        // 旧服务可能还指向别的安装位置。
        if (Svc.Exists(Defs.ServiceName))
        {
            Svc.Stop(Defs.ServiceName);
            Svc.Delete(Defs.ServiceName);
            if (!Svc.WaitStopped(Defs.ServiceName, 10_000))
                throw new InvalidOperationException(
                    "旧采集服务未能在 10 秒内停止（可能卡在「停止中」状态），请重启系统后重新运行安装程序。");
        }

        var create = Svc.Create(Defs.ServiceName, bin);
        if (!create.Ok)
            throw new InvalidOperationException(
                "创建采集服务失败：" + create.Output +
                "。若提示服务已存在或已标记删除，通常是旧服务尚未完全停止，请重启系统后重试。");
        Svc.SetDescription(Defs.ServiceName, Defs.ServiceDescription);
        // 故障自恢复：采集端崩溃后 60 秒自动拉起，监控工具不该等人手动重启服务
        Svc.Recover(Defs.ServiceName);

        var start = Svc.Start(Defs.ServiceName);
        if (!start.Ok) throw new InvalidOperationException("采集服务启动失败：" + start.Output);
        // 启动成功即返回；RUNNING 状态由主应用界面在线呈现（快照驱动），这里不轮询。
        return Defs.ServiceName + "（自动启动）";
    }

    private string CreateShortcuts()
    {
        var exe = Path.Combine(InstallDir, Defs.AppExeName);
        var setup = Path.Combine(InstallDir, Defs.SetupExeName);

        var programs = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Programs), "NetPeek");
        Directory.CreateDirectory(programs);
        CreateLnk(exe, Path.Combine(programs, "NetPeek.lnk"), "NetPeek 网络流量监控", iconTarget: exe);
        CreateLnk(setup, Path.Combine(programs, "卸载 NetPeek.lnk"), "卸载 NetPeek", args: "--uninstall", iconTarget: exe);

        if (DesktopShortcut)
        {
            CreateLnk(exe,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "NetPeek.lnk"),
                "NetPeek 网络流量监控", iconTarget: exe);
        }
        return DesktopShortcut ? "开始菜单 + 桌面" : "开始菜单";
    }

    private string WriteUninstallKey()
    {
        var setup = Path.Combine(InstallDir, Defs.SetupExeName);
        var exe = Path.Combine(InstallDir, Defs.AppExeName);
        using var key = Registry.LocalMachine.CreateSubKey(Defs.UninstallKeyPath, writable: true);
        key.SetValue("DisplayName", "NetPeek");
        key.SetValue("DisplayVersion", VersionText());
        key.SetValue("DisplayIcon", exe + ",0");
        key.SetValue("InstallLocation", InstallDir);
        key.SetValue("UninstallString", "\"" + setup + "\" --uninstall");
        key.SetValue("QuietUninstallString", "\"" + setup + "\" --uninstall --silent");
        key.SetValue("Publisher", Defs.Publisher);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        // 只问大小不取内容：这里再 Read 一遍等于把 ~52MB payload 白白 memcpy 进内存
        var sizeKb = (Payload.SizeOf(Payload.AppResource) + Payload.SizeOf(Payload.CollectorResource)) / 1024;
        key.SetValue("EstimatedSize", (int)Math.Min(sizeKb, int.MaxValue), RegistryValueKind.DWord); // 控制面板按 KB 计
        return "HKLM\\" + Defs.UninstallKeyPath;
    }

    // ---------- 安装前检查 ----------

    /// 已安装的 NetPeek（按卸载键）。欢迎页据此把目录预填成原位置、文案切成「更新」——
    /// 不预填的话用户照着默认目录点下去，旧目录里的主程序就成了没人管的孤儿。
    public static (string Dir, string Version)? FindExisting()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(Defs.UninstallKeyPath);
            if (key?.GetValue("InstallLocation") as string is not { Length: > 0 } loc) return null;
            var dir = ValidateDir(loc);
            if (!File.Exists(Path.Combine(dir, Defs.AppExeName))) return null;
            return (dir, key.GetValue("DisplayVersion") as string ?? "");
        }
        catch
        {
            return null; // 键被改坏/目录不合法：当作全新安装
        }
    }

    /// 本次安装要占的磁盘空间：两个 payload + 安装器自复制。缺 payload（开发构建）时按 0 算。
    public static long RequiredBytes()
    {
        long total = 0;
        if (Payload.HasAll())
            total += Payload.SizeOf(Payload.AppResource) + Payload.SizeOf(Payload.CollectorResource);
        if (Environment.ProcessPath is { } self && File.Exists(self))
            total += new FileInfo(self).Length;
        return total;
    }

    /// 每次开始安装或重试前的生产检查，失败抛带中文原因的异常（UI 原地显示）。
    /// 放在步骤之外：这些条件不满足时一步都不该开始，免得走到第二步才翻车再回滚。
    public static void Preflight(string dir)
    {
        if (!Payload.HasAll())
            throw new InvalidOperationException("安装包不完整（内嵌产物缺失），请用 scripts/build-installer.ps1 重新构建。");

        // 安装器必须是发布形态的单文件 bundle。从构建树（bin\...\win-x64）直接跑也能
        // 启动——托管体在旁边的 NetPeek.Setup.dll 里——但 WriteFiles 的自复制只拷 exe，
        // 装出去的卸载器在安装目录找不到任何依赖，hostfxr 启动即死（事件日志 .NET
        // Runtime 1023，无 UAC 无弹窗，「卸载」点了毫无反应，2026-11-14 实证）。
        // 发布产物把依赖全打进 exe，拷单文件才成立；旁边有同名校 dll 即判定为构建树产物。
        var self = Environment.ProcessPath;
        if (self is not null && File.Exists(Path.ChangeExtension(self, ".dll")))
            throw new InvalidOperationException(
                "当前安装器是未打包的构建产物，装出去的卸载器将无法运行。请改用 scripts/build-installer.ps1 产出的 dist\\NetPeek.Setup.exe 运行安装。");

        if (dir.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException("不能安装到网络位置，请选择本机磁盘上的目录。");

        var drive = new DriveInfo(Path.GetPathRoot(dir)!);
        if (!drive.IsReady)
            throw new InvalidOperationException($"磁盘 {drive.Name} 当前不可用，请换一个目录。");
        if (drive.DriveType is DriveType.Network or DriveType.CDRom)
            throw new InvalidOperationException("不能安装到网络驱动器或光驱，请选择本机磁盘上的目录。");

        // 采集服务以 SYSTEM 运行，安装目录必须能收紧 ACL；FAT32/exFAT 没有 ACL，
        // 装上去等于任何用户都能替换 SYSTEM 要执行的 EXE。
        if (!string.Equals(drive.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(drive.DriveFormat, "ReFS", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"磁盘 {drive.Name} 是 {drive.DriveFormat} 格式，不支持访问权限控制，采集服务不能装在这里。请选择 NTFS 磁盘上的目录。");

        // 留 16MB 余量：WebView2 引导器（~2MB）也落在安装目录
        var need = RequiredBytes() + 16L * 1024 * 1024;
        if (drive.AvailableFreeSpace < need)
            throw new InvalidOperationException(
                $"磁盘 {drive.Name} 空间不足：需要约 {FormatSize(need)}，可用 {FormatSize(drive.AvailableFreeSpace)}。");
    }

    public static string FormatSize(long bytes) =>
        bytes >= 1024L * 1024 * 1024
            ? $"{bytes / (1024.0 * 1024 * 1024):0.0} GB"
            : $"{bytes / (1024.0 * 1024):0.0} MB";

    // ---------- 公用小件 ----------

    public static string VersionText() =>
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.1.0";

    /// 枚举 HKLM 卸载键，按 DisplayName 找 MSI 的 ProductCode（UninstallString 里的 GUID）。
    /// 64 位与 32 位视图都扫：当前 MSI 是 Win64=yes（键在 64 位视图），但把 32 位视图
    /// 也扫上没有成本，未来若出 x86 包迁移不掉才是真坑。
    private static List<string> FindMsiProductCodes(string displayName)
    {
        var codes = new List<string>();
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var root = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
            if (root is null) continue;
            foreach (var sub in root.GetSubKeyNames())
            {
                using var k = root.OpenSubKey(sub);
                if (k?.GetValue("DisplayName") as string is not { } name) continue;
                if (!string.Equals(name.Trim(), displayName, StringComparison.OrdinalIgnoreCase)) continue;
                var uninstallString = k.GetValue("UninstallString") as string ?? "";
                if (!uninstallString.Contains("msiexec", StringComparison.OrdinalIgnoreCase)) continue;
                var m = Regex.Match(uninstallString, @"\{[0-9A-Fa-f\-]{36}\}");
                if (m.Success && !codes.Contains(m.Value)) codes.Add(m.Value);
            }
        }
        return codes;
    }

    private static void RunMsiexec(string args)
    {
        // 绝对路径启动：UseShellExecute=false 下用裸名 "msiexec" 会按标准搜索顺序解析（含
        // setup.exe 自身目录与 CWD 优先于 System32），提权进程会被同名 EXE 植入劫持。
        using var p = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        })!;
        if (!p.WaitForExit(120_000))
        {
            try { p.Kill(entireProcessTree: true); } catch { /* 已退出等场景忽略 */ }
            throw new InvalidOperationException("旧 MSI 卸载超时（120 秒未完成），已终止 msiexec；请重启系统后重新运行安装程序。");
        }
        // 0 = 成功；3010 = 成功但需重启（旧文件可能仍被占用，真撞锁会在写文件一步
        // 带上下文报错）。其余退出码（1603 权限失败、1602 用户取消…）是真失败：
        // 不查就会误报「已卸载旧 MSI 版」，控制面板残留双卸载入口（二次复审 P2）。
        var msiCode = p.ExitCode;
        if (msiCode != 0 && msiCode != 3010)
            throw new InvalidOperationException(
                $"旧 MSI 卸载失败（msiexec 退出码 {msiCode}）。请先在「设置 - 应用」里手动卸载旧版 NetPeek，再重新运行安装程序。");
    }

    /// 关掉指定名字的主应用进程。只杀 exe 路径落在目标目录里的实例：dev 版
    /// （D:\NetPeek\...）天然不在安装目录，不会误伤 —— §39.4 的并存语义保持。
    public static void KillApp(string installDir, string processName, List<string>? notes = null)
    {
        // 进程名必须不带扩展名：GetProcessesByName 按「友好名」精确匹配，
        // 传 "NetPeek.exe" 恒返回空 —— 覆盖安装杀不掉托盘常驻的旧进程，
        // 写文件必撞映像锁（复审抓到的 P0）。这里统一规范化，调用方传哪种都行。
        var procName = Path.GetFileNameWithoutExtension(processName);
        var prefix = Path.GetFullPath(installDir).TrimEnd('\\') + "\\";
        foreach (var p in Process.GetProcessesByName(procName))
        {
            try
            {
                var path = p.MainModule?.FileName;
                if (path is null || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                // 本应用 Close 语义是隐藏到托盘，CloseMainWindow 永远收不了场；
                // 没有可见主窗口时直接强杀，省掉白等的 3 秒（二次复审 P3-2）。
                // 仍保留一次温和尝试：万一对方主窗口可见且真的响应关闭，好过直接撕。
                if (p.MainWindowHandle == 0 || !p.CloseMainWindow())
                {
                    p.Kill(entireProcessTree: true);
                    // Kill 是异步通知，进程树真正退出要一点时间；紧接着的文件写入
                    // 要等映像锁释放。不等的话卸载/覆盖安装会随机撞「文件被占用」。
                    p.WaitForExit(5000);
                }
                else if (!p.WaitForExit(3000))
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(5000);
                }
                notes?.Add($"已关闭运行中的 {procName}");
            }
            catch { /* 权限/已退出等场景忽略：随后的文件操作会兜底报错 */ }
            finally { p.Dispose(); }
        }
    }

    /// 收紧目录 DACL：关闭继承（不让宽松父目录把「Users 可写」继承下来），
    /// 只授 SYSTEM / Administrators 完全控制、Users 读取+执行。
    /// 用于让 LocalSystem 服务的 EXE 目录不可被普通用户写入，杜绝 EXE 替换 / DLL 劫持提权。
    private static void HardenDirAcl(string dir)
    {
        var info = new DirectoryInfo(dir);
        var sec = new DirectorySecurity();

        // 断继承、不保留继承来的规则：从一张干净的 ACL 重建，避免父目录的宽松授权残留。
        sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        var inherit = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;

        sec.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
        sec.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
            FileSystemRights.ReadAndExecute, inherit, PropagationFlags.None, AccessControlType.Allow));

        // Owner 显式改掉：否则若目标目录是被普通用户预先创建/占有的（非默认安装位置），
        // 原所有者会保留隐式的 READ_CONTROL/WRITE_DAC，加固后仍能改回 DACL 给自己授写、
        // 替换以 SYSTEM 运行的 collector EXE —— 本地提权。只加 AccessRule 不设 Owner 堵不住这条路。
        //
        // 只能设成 Administrators，不能设 SYSTEM：内核只允许把 Owner 设成令牌里带
        // SE_GROUP_OWNER 的 SID（本用户 / Administrators），设别的 SID 要启用 SeRestorePrivilege。
        // UAC 提权令牌里这个特权默认是禁用的，设 SYSTEM 必报 ERROR_INVALID_OWNER（1307，
        // 「The security identifier is not allowed to be the owner of this object」）——
        // 开发机终端常带着已启用的特权，所以本地跑不出来、用户机器上装一次挂一次。
        // Program Files 下的目录本来也是 Administrators 所有，普通用户同样拿不到 WRITE_DAC。
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        sec.SetOwner(admins);
        sec.SetGroup(admins);
        info.SetAccessControl(sec);
    }

    private static void CreateLnk(string target, string lnkPath, string desc, string? args = null, string? iconTarget = null)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("WScript.Shell COM 不可用");
        dynamic shell = Activator.CreateInstance(type)!;
        try
        {
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            try
            {
                shortcut.TargetPath = target;
                shortcut.WorkingDirectory = Path.GetDirectoryName(target)!;
                if (args is not null) shortcut.Arguments = args;
                shortcut.Description = desc;
                shortcut.IconLocation = (iconTarget ?? target) + ",0";
                shortcut.Save();
            }
            finally
            {
                Marshal.ReleaseComObject(shortcut);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(shell);
        }
    }

    /// 安装失败补偿清理（自研安装器没有 MSI 的事务回滚，做「尽力清到可重装」）：
    /// 服务停删（防半成品 binPath 反复崩溃启动）、卸载键、快捷方式都回退；
    /// 程序文件**保留**——覆盖安装场景删文件会毁掉旧版残留，重装直接覆盖即可。
    /// 各动作独立 try：任何一步失败都记录后继续，不让补偿自身抛异常。
    ///
    /// 已知局限（无法完美解决）：补偿分不清「本次新建的」和「旧版原有的」。
    /// 快捷方式按本次具体文件名逐个删、目录空了才删，旧版组里其他内容尽量保住；
    /// 卸载键没有旧值可恢复，维持整树删除 —— 半写的键比缺失更糟，重装即恢复。
    public void Compensate(int failedStepIndex, List<string> log)
    {
        void Try(string what, Action act)
        {
            try { act(); log.Add("已回退：" + what); }
            catch (Exception ex) { log.Add($"回退失败（{what}）：{ex.Message}"); }
        }

        for (var i = failedStepIndex; i >= 0; i--)
        {
            switch (i)
            {
                case 5: // 登记卸载信息
                    Try("卸载登记", () =>
                        Registry.LocalMachine.DeleteSubKeyTree(Defs.UninstallKeyPath, throwOnMissingSubKey: false));
                    break;
                case 4: // 创建快捷方式
                    Try("快捷方式", () =>
                    {
                        var programs = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.Programs), "NetPeek");
                        // 只删本次安装会写的两枚 lnk，不递归删整个目录：
                        // 覆盖安装失败时目录里可能还有旧版快捷方式，整删等于把旧版的
                        // 开始菜单入口一并带走。目录空了才收掉空壳。
                        if (Directory.Exists(programs))
                        {
                            foreach (var lnk in new[] { "NetPeek.lnk", "卸载 NetPeek.lnk" })
                            {
                                var p = Path.Combine(programs, lnk);
                                if (File.Exists(p)) File.Delete(p);
                            }
                            if (!Directory.EnumerateFileSystemEntries(programs).Any())
                                Directory.Delete(programs);
                        }
                        var desktop = Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "NetPeek.lnk");
                        if (File.Exists(desktop)) File.Delete(desktop);
                    });
                    break;
                case 3: // 安装并启动采集服务
                    Try("采集服务", () =>
                    {
                        if (!Svc.Exists(Defs.ServiceName)) return;
                        Svc.Stop(Defs.ServiceName);
                        Svc.Delete(Defs.ServiceName);
                    });
                    break;
            }
        }
        log.Add("程序文件保留在 " + InstallDir + "（重装可直接覆盖，或手动删除）");
    }
}

/// WebView2 运行时的检测与静默安装，全部按微软官方文档落地。
/// 检测：pv 值（64 位系统查 HKLM\SOFTWARE\WOW6432Node 下的 EdgeUpdate Clients 键，
/// 或 HKCU 同名键）；>0.0.0.0 即已装。安装：官方引导器（约 2MB）静默跑，
/// 与 Tauri 官方安装器的 downloadBootstrapper 默认行为一致。
internal static class WebView2Runtime
{
    private const string ClientsGuid = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}";

    /// 官方固定链接（learn.microsoft.com 的分发文档引用的 Bootstrapper 下载入口）。
    private const string BootstrapperUrl = "https://go.microsoft.com/fwlink/?linkid=2124701";

    public static string? FindVersion()
    {
        foreach (var (root, path) in new[]
        {
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\" + ClientsGuid),
            (Registry.CurrentUser, @"Software\Microsoft\EdgeUpdate\Clients\" + ClientsGuid),
        })
        {
            using var k = root.OpenSubKey(path);
            if (k?.GetValue("pv") as string is not { Length: > 0 } pv) continue;
            if (pv != "0.0.0.0") return pv;
        }
        return null;
    }

    public static void InstallViaBootstrapper(string workDir)
    {
        // 落到受保护目录（安装目录，ACL 已收紧到「普通用户不可写」）而不是 %TEMP%，
        // 断掉「提权进程从世界可写目录旁路加载恶意 DLL」的路径。
        var bootstrapper = Path.Combine(workDir, "MicrosoftEdgeWebview2Setup.exe");
        try
        {
            using (var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromMinutes(3) })
            {
                // Step 委托在后台线程同步执行（RunSteps 的 Task.Run），阻塞取回即可。
                // 下载失败必须翻译成中文可操作信息：HttpClient 抛的是英文原始异常，
                // 直接冒给用户只会看到一堆 "The SSL connection could not be established"。
                byte[] bytes;
                try
                {
                    bytes = http.GetByteArrayAsync(BootstrapperUrl).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        "下载 WebView2 引导器失败（需要联网）：" + ex.Message +
                        "。可从 https://developer.microsoft.com/microsoft-edge/webview2 手动安装 Evergreen Runtime 后重试。");
                }
                File.WriteAllBytes(bootstrapper, bytes);
            }

            // 提权执行前必须验签：确认这是微软签名的真引导器，而不是被中间人/重定向替换的
            // 任意 EXE（HTTPS 只保通道，不保内容正版）。验签失败即删文件、拒绝执行。
            VerifyMicrosoftSignature(bootstrapper);

            using var p = Process.Start(new ProcessStartInfo(bootstrapper, "/silent /install")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            })!;
            // 引导器要联网拉完整运行时（百 MB 级），给足 6 分钟。
            // 超时**故意不 Kill**（二次复审 P3 定为保留行为）：半截杀掉 WebView2
            // 安装可能留下损坏的运行时；让引导器在后台继续装，即便本次中止，
            // 它稍后装完，下次运行检测到 pv 就会跳过 —— 行为可自愈。
            if (!p.WaitForExit(360_000))
            {
                throw new InvalidOperationException(
                    "WebView2 运行时自动安装超时（6 分钟未完成），安装进程已留在后台继续。" +
                    "稍等片刻后重新运行安装程序即可继续；也可从 " +
                    "https://developer.microsoft.com/microsoft-edge/webview2 手动安装 Evergreen Runtime。");
            }
            if (p.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    "WebView2 运行时自动安装未成功（引导器退出码 " + p.ExitCode + "，需要联网）。" +
                    "请从 https://developer.microsoft.com/microsoft-edge/webview2 手动安装 Evergreen Runtime 后重试。");
            }
        }
        finally
        {
            // 用完即清，不在安装目录留 2MB 的引导器残骸；进程未退等场景删不掉就算了。
            try { File.Delete(bootstrapper); } catch { }
        }
    }

    /// 校验 EXE 具备有效的 Authenticode 签名且签名者为 Microsoft。
    /// 用系统权威的 WinVerifyTrust（WINTRUST_ACTION_GENERIC_VERIFY_V2）做完整信任校验 ——
    /// 链、时间戳、以及吊销状态都按系统策略走，比旧实现（X509Chain + RevocationMode.NoCheck +
    /// 主题子串匹配，吊销但仍能建链的证书会误放）严格得多。WinVerifyTrust 通过后再取签名者
    /// 证书确认主题含「Microsoft Corporation」，挡掉「签名有效但签发者不是微软」的替换件。
    private static void VerifyMicrosoftSignature(string filePath)
    {
        // 1) 先走 WinVerifyTrust，吊销检查覆盖整条链。
        var status = NativeTrust.VerifyFile(filePath, checkRevocation: true);

        // 吊销状态联网拿不到（离线环境 / OCSP 不可达）时不致命：链与签名本身已校验，
        // 退回「不查吊销」再校一次，避免离线安装被误伤。但**明确吊销**（CERT_E_REVOKED）
        // 绝不放行 —— 那正是旧实现漏掉、本次要堵上的口子。
        if (status == NativeTrust.CERT_E_REVOCATION_FAILURE
            || status == NativeTrust.CRYPT_E_REVOCATION_OFFLINE)
        {
            status = NativeTrust.VerifyFile(filePath, checkRevocation: false);
        }

        if (status != 0)
        {
            try { File.Delete(filePath); } catch { }
            throw new InvalidOperationException(
                "WebView2 引导器数字签名校验失败（可能是下载被篡改或证书被吊销，错误码 0x" +
                status.ToString("X8") + "），已拒绝执行。请从 " +
                "https://developer.microsoft.com/microsoft-edge/webview2 手动安装 Evergreen Runtime。");
        }

        // 2) 签名可信，再确认签名者确为 Microsoft（WinVerifyTrust 只保证「某个受信证书签的」，
        //    不保证是谁；不查这一步，任意受信 CA 签的 EXE 都能过）。
        string subject;
        try
        {
            var cert = System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(filePath);
            using var signer = new System.Security.Cryptography.X509Certificates.X509Certificate2(cert);
            subject = signer.Subject;
        }
        catch (Exception ex)
        {
            try { File.Delete(filePath); } catch { }
            throw new InvalidOperationException(
                "WebView2 引导器无法读取签名者证书，已拒绝执行。请从 " +
                "https://developer.microsoft.com/microsoft-edge/webview2 手动安装 Evergreen Runtime。内部信息：" + ex.Message);
        }

        if (subject.IndexOf("Microsoft Corporation", StringComparison.OrdinalIgnoreCase) < 0)
        {
            try { File.Delete(filePath); } catch { }
            throw new InvalidOperationException(
                "WebView2 引导器签名者不是 Microsoft（实为：" + subject + "），已拒绝执行。请从 " +
                "https://developer.microsoft.com/microsoft-edge/webview2 手动安装 Evergreen Runtime。");
        }
    }

    /// WinVerifyTrust 的最小 P/Invoke 封装：只做「文件 Authenticode 是否可信」这一件事。
    private static class NativeTrust
    {
        // WinVerifyTrust 可能返回的部分状态码（HRESULT）。
        internal const uint CERT_E_REVOCATION_FAILURE = 0x800B010E;
        internal const uint CRYPT_E_REVOCATION_OFFLINE = 0x80092013;

        private static readonly Guid WINTRUST_ACTION_GENERIC_VERIFY_V2 =
            new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

        private const uint WTD_UI_NONE = 2;
        private const uint WTD_REVOKE_NONE = 0;
        private const uint WTD_REVOKE_WHOLECHAIN = 1;
        private const uint WTD_CHOICE_FILE = 1;
        private const uint WTD_STATEACTION_VERIFY = 1;
        private const uint WTD_STATEACTION_CLOSE = 2;
        private const uint WTD_REVOCATION_CHECK_CHAIN = 0x00000040;

        internal static uint VerifyFile(string path, bool checkRevocation)
        {
            var fileInfo = new WINTRUST_FILE_INFO
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
                pcwszFilePath = path,
                hFile = IntPtr.Zero,
                pgKnownSubject = IntPtr.Zero,
            };

            var pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
            try
            {
                Marshal.StructureToPtr(fileInfo, pFile, false);
                var data = new WINTRUST_DATA
                {
                    cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                    pPolicyCallbackData = IntPtr.Zero,
                    pSIPClientData = IntPtr.Zero,
                    dwUIChoice = WTD_UI_NONE,
                    fdwRevocationChecks = checkRevocation ? WTD_REVOKE_WHOLECHAIN : WTD_REVOKE_NONE,
                    dwUnionChoice = WTD_CHOICE_FILE,
                    pFile = pFile,
                    dwStateAction = WTD_STATEACTION_VERIFY,
                    hWVTStateData = IntPtr.Zero,
                    pwszURLReference = IntPtr.Zero,
                    dwProvFlags = checkRevocation ? WTD_REVOCATION_CHECK_CHAIN : 0,
                    dwUIContext = 0,
                    pSignatureSettings = IntPtr.Zero,
                };

                var action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
                var result = WinVerifyTrust(IntPtr.Zero, ref action, ref data);

                // 无论结果如何都要以 CLOSE 收尾，释放 WinVerifyTrust 分配的状态数据。
                data.dwStateAction = WTD_STATEACTION_CLOSE;
                WinVerifyTrust(IntPtr.Zero, ref action, ref data);

                return unchecked((uint)result);
            }
            finally
            {
                Marshal.DestroyStructure<WINTRUST_FILE_INFO>(pFile);
                Marshal.FreeHGlobal(pFile);
            }
        }

        [DllImport("wintrust.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = false)]
        private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, ref WINTRUST_DATA pWVTData);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WINTRUST_FILE_INFO
        {
            public uint cbStruct;
            [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
            public IntPtr hFile;
            public IntPtr pgKnownSubject;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WINTRUST_DATA
        {
            public uint cbStruct;
            public IntPtr pPolicyCallbackData;
            public IntPtr pSIPClientData;
            public uint dwUIChoice;
            public uint fdwRevocationChecks;
            public uint dwUnionChoice;
            public IntPtr pFile;
            public uint dwStateAction;
            public IntPtr hWVTStateData;
            public IntPtr pwszURLReference;
            public uint dwProvFlags;
            public uint dwUIContext;
            public IntPtr pSignatureSettings;
        }
    }
}
