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

    private readonly InstallTransaction _transaction = new();
    private InstallFile[] _files = [];
    private (string Live, string Staged, string? Backup)[] _shortcuts = [];
    private InstallRegistrySnapshot? _uninstall;
    private bool _canRestoreFiles = true;
    private bool _oldImagePathNeedsRestore;
    private string? _oldImagePath;
    private bool _hadService;
    private Guid _volumeId;
    private string CollectorDir => Path.Combine(InstallDir, Defs.CollectorRelDir);

    private void CheckInstallVolume() => InstallVolume.RequireIdentity(InstallDir, _volumeId, InstallVolume.Resolve);

    private void CheckBeforeSwitch()
    {
        CheckInstallVolume();
        InstallFile.CheckCollectorDirectory(CollectorDir);
    }

    public List<Step> BuildSteps() => new()
    {
        new("暂存安装包并备份旧版", Prepare),
        new("确保 WebView2 运行时", EnsureWebView2),
        new("停止旧版并切换程序文件", SwitchFiles),
        new("安装并启动采集服务", SetupService),
        new("创建快捷方式", CreateShortcuts),
        new("登记卸载信息", WriteUninstallKey),
    };

    public InstallTransaction.Result Rollback(List<string> log) => _transaction.Rollback(log);
    public string? Commit() => _transaction.Commit();

    /// 盘根及系统目录不是专用安装目录；在进行任何安装或清理前拒绝。
    public static string ValidateDir(string dir)
    {
        var full = Path.GetFullPath(dir).TrimEnd('\\');

        // 继续拒绝旧安装器不支持的路径字符，以免生成不兼容的卸载登记。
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

    private string Prepare()
    {
        var volume = InstallVolume.Query(InstallDir);
        CheckRegisteredVolume();
        _volumeId = volume.Id;
        CheckBeforeSwitch();
        var work = Path.Combine(volume.Root, ".NetPeek-setup-" + Guid.NewGuid().ToString("N"));
        InstallTransaction.CreateProtectedDirectory(work, InstallDirSecurity(allowUsers: false));
        _transaction.Workspace = work;
        _transaction.CheckWorkspaceVolume = () => InstallVolume.RequireIdentity(work, _volumeId, InstallVolume.Resolve);
        var staged = Path.Combine(work, "new");
        var old = Path.Combine(work, "backup");
        _transaction.TrackScratch(staged, isDirectory: true);
        _transaction.TrackScratch(old, isDirectory: true);
        // 同卷移动保留对象 ACL，给新程序单独设置最终访问权限。
        InstallTransaction.CreateProtectedDirectory(staged, InstallDirSecurity());
        Directory.CreateDirectory(old);
        var files = new List<InstallFile>
        {
            new(Path.Combine(InstallDir, Defs.AppExeName), Path.Combine(staged, Defs.AppExeName), Path.Combine(old, Defs.AppExeName), false),
            new(Path.Combine(InstallDir, Defs.CollectorRelDir), Path.Combine(staged, Defs.CollectorRelDir), Path.Combine(old, Defs.CollectorRelDir), true),
        };
        var self = Environment.ProcessPath ?? throw new InvalidOperationException("找不到当前安装器文件。");
        var setup = Path.Combine(InstallDir, Defs.SetupExeName);
        if (!string.Equals(self, setup, StringComparison.OrdinalIgnoreCase))
            files.Add(new(setup, Path.Combine(staged, Defs.SetupExeName), Path.Combine(old, Defs.SetupExeName), false));
        _files = files.ToArray();
        foreach (var file in _files) file.Snapshot(_transaction);

        File.WriteAllBytes(_files[0].Staged, Payload.Read(Payload.AppResource));
        Directory.CreateDirectory(_files[1].Staged);
        File.WriteAllBytes(Path.Combine(staged, Defs.CollectorExeRelPath), Payload.Read(Payload.CollectorResource));
        if (_files.Length == 3) File.Copy(self, _files[2].Staged);

        PrepareShortcuts(work);
        _uninstall = new InstallRegistrySnapshot(Registry.LocalMachine, Defs.UninstallKeyPath, UninstallValueNames);
        _uninstall.Capture();
        return "安装包与旧版备份已就绪";
    }

    private string SwitchFiles()
    {
        CheckBeforeSwitch();
        var notes = new List<string>();
        // MSI 不属于本事务；即使 msiexec 报错，也不能保证没有外部改动。
        foreach (var code in FindMsiProductCodes(Defs.LegacyMsiDisplayName))
        {
            CheckBeforeSwitch();
            _transaction.Note("旧 MSI 的卸载不在回退范围内，失败后可能需要重新安装该旧版。", retainBackup: true);
            RunMsiexec($"/x {code} /qn /norestart");
            notes.Add("已卸载旧 MSI 版 " + code);
        }

        var name = Defs.ServiceName;
        var state = Svc.GetState(name);
        if (state is not (Svc.State.Missing or Svc.State.Stopped or Svc.State.Running))
            throw new InvalidOperationException("旧采集服务处于不稳定状态，未切换文件。请等待或重启后重试。");
        _hadService = state != Svc.State.Missing;
        if (_hadService)
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
            _oldImagePath = key?.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
            if (string.IsNullOrWhiteSpace(_oldImagePath)) throw new InvalidOperationException("无法备份旧采集服务的启动路径。");
        }
        CheckBeforeSwitch();
        if (state == Svc.State.Running)
        {
            _transaction.Record("旧采集服务运行状态", () =>
            {
                CheckInstallVolume();
                if (!_canRestoreFiles || _files[1].UndoFailed || _oldImagePathNeedsRestore)
                    throw new InvalidOperationException("旧采集器文件或服务路径未恢复，没有重新启动服务。");
                if (Svc.GetState(name) == Svc.State.Running) return;
                Svc.StopConfirmed(name);
                Svc.StartRunning(name);
            });
            Svc.StopConfirmed(name);
        }

        CheckBeforeSwitch();
        KillApp(InstallDir, Defs.AppExeName, notes);
        CheckBeforeSwitch();
        if (!InstallFile.Exists(InstallDir, isDirectory: true))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(InstallDir)!);
            InstallTransaction.CreateProtectedDirectory(InstallDir, InstallDirSecurity());
            _transaction.Record("新安装目录", () => DeleteEmptyDirectory(InstallDir));
        }
        else
        {
            HardenDirAcl(InstallDir);
            _transaction.Note("安装目录的访问权限加固不会撤销。");
        }
        foreach (var file in _files)
        {
            CheckBeforeSwitch();
            _transaction.CheckWorkspaceVolume!();
            file.Swap(_transaction, () =>
            {
                CheckInstallVolume();
                _transaction.CheckWorkspaceVolume!();
                return _canRestoreFiles;
            });
        }
        notes.Add("已切换程序文件");
        return string.Join("；", notes);
    }

    /// WebView2 运行时保障（对照微软官方分发文档实现的 downloadBootstrapper 等效流程）：
    /// 已装则秒过；缺失则下载官方引导器静默安装。Tauri 自研安装器不实现这步
    /// 等效于官方标注不推荐的 skip 模式，精简系统上主程序会白窗闪退。
    private string EnsureWebView2()
    {
        var installed = WebView2Runtime.FindVersion();
        if (installed is not null) return "已存在 " + installed;

        CheckBeforeSwitch();
        _transaction.CheckWorkspaceVolume!();
        // WebView2 是系统组件；运行成功或部分安装都不是本事务能撤销的。
        _transaction.Note("WebView2 运行时的系统级安装不在回退范围内。");
        var bootstrapper = Path.Combine(_transaction.Workspace!, WebView2Runtime.BootstrapperName);
        _transaction.TrackScratch(bootstrapper);
        WebView2Runtime.InstallViaBootstrapper(bootstrapper);
        var now = WebView2Runtime.FindVersion();
        return now is null
            ? "引导器执行完毕但未检出运行时（主程序可能需要重启后再开）"
            : "已自动安装 " + now;
    }

    private string SetupService()
    {
        CheckBeforeSwitch();
        var bin = Path.Combine(InstallDir, Defs.CollectorExeRelPath);

        var name = Defs.ServiceName;
        if (_hadService)
        {
            if (!MatchesServicePath(_oldImagePath!, bin))
            {
                _oldImagePathNeedsRestore = true;
                _transaction.Record("旧采集服务启动路径", () =>
                {
                    if (!_canRestoreFiles) throw new InvalidOperationException("采集服务尚未确认停止。");
                    Svc.SetImagePath(name, _oldImagePath!);
                    _oldImagePathNeedsRestore = false;
                });
                Svc.SetImagePath(name, "\"" + bin + "\"");
            }
        }
        else
        {
            var create = Svc.Create(name, bin);
            if (!create.Ok)
            {
                _transaction.Note("创建采集服务未确认成功，未删除未能确认归属的服务项。");
                throw new InvalidOperationException("创建采集服务失败：" + create.Output);
            }
            _transaction.Record("本次新建的采集服务", () =>
            {
                if (!_canRestoreFiles) throw new InvalidOperationException("采集服务尚未确认停止。");
                Svc.DeleteConfirmed(name);
            });
            Svc.SetDescription(name, Defs.ServiceDescription);
            Svc.Recover(name);
        }

        _transaction.Record("本次启动的采集服务", () =>
        {
            _canRestoreFiles = false;
            Svc.StopConfirmed(name);
            _canRestoreFiles = true;
        });
        Svc.StartRunning(name);
        return name + (_hadService ? "（已保留服务注册，正在运行）" : "（自动启动，正在运行）");
    }

    internal static bool MatchesServicePath(string commandLine, string expectedPath)
    {
        var value = Environment.ExpandEnvironmentVariables(commandLine).Trim();
        if (value.Length > 1 && value[0] == '"' && value[^1] == '"') value = value[1..^1];
        else if (value.Any(char.IsWhiteSpace)) return false; // 不保留带空格的未加引号启动路径
        return string.Equals(value, expectedPath, StringComparison.OrdinalIgnoreCase);
    }

    private void PrepareShortcuts(string work)
    {
        var exe = Path.Combine(InstallDir, Defs.AppExeName);
        var setup = Path.Combine(InstallDir, Defs.SetupExeName);
        var programs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "NetPeek");
        var paths = new List<(string Live, string Target, string Description, string? Args)>
        {
            (Path.Combine(programs, "NetPeek.lnk"), exe, "NetPeek 网络流量监控", null),
            (Path.Combine(programs, "卸载 NetPeek.lnk"), setup, "卸载 NetPeek", "--uninstall"),
        };
        if (DesktopShortcut)
            paths.Add((Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "NetPeek.lnk"),
                exe, "NetPeek 网络流量监控", null));

        _shortcuts = paths.Select((link, index) =>
        {
            var staged = Path.Combine(work, $"new-link-{index}.lnk");
            var backup = InstallFile.Exists(link.Live, false) ? Path.Combine(work, $"old-link-{index}.lnk") : null;
            if (backup is not null)
            {
                _transaction.TrackScratch(backup);
                File.Copy(link.Live, backup);
            }
            _transaction.TrackScratch(staged);
            CreateLnk(link.Target, staged, link.Description, link.Args, exe);
            return (link.Live, staged, backup);
        }).ToArray();
    }

    private string CreateShortcuts()
    {
        foreach (var (live, staged, backup) in _shortcuts)
        {
            var parent = Path.GetDirectoryName(live)!;
            if (!Directory.Exists(parent))
            {
                Directory.CreateDirectory(parent);
                _transaction.Record("新快捷方式目录", () => DeleteEmptyDirectory(parent));
            }
            InstallShortcut.CopyOver(staged, live);
            _transaction.Record("快捷方式", () =>
            {
                if (backup is null) File.Delete(live);
                else InstallShortcut.CopyOver(backup, live);
            });
        }
        return DesktopShortcut ? "开始菜单 + 桌面" : "开始菜单";
    }

    private static void DeleteEmptyDirectory(string path)
    {
        if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
    }

    private static readonly string[] UninstallValueNames =
    ["DisplayName", "DisplayVersion", "DisplayIcon", "InstallLocation", Defs.InstallVolumeValue, "UninstallString", "QuietUninstallString", "Publisher", "NoModify", "NoRepair", "EstimatedSize"];

    private static void CheckRegisteredVolume()
    {
        using var key = Registry.LocalMachine.OpenSubKey(Defs.UninstallKeyPath);
        if (key?.GetValue(Defs.InstallVolumeValue, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not { } value)
            return;
        var expected = InstallVolume.ParseRegisteredId(value);
        if (key.GetValue("InstallLocation", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string location)
            throw new IOException("卸载登记缺少有效的安装目录，不覆盖原登记。");
        InstallVolume.RequireIdentity(ValidateDir(UninstallFiles.LocalPath(location)), expected, InstallVolume.Resolve);
    }

    private string WriteUninstallKey()
    {
        CheckRegisteredVolume();
        CheckBeforeSwitch();
        var setup = Path.Combine(InstallDir, Defs.SetupExeName);
        var exe = Path.Combine(InstallDir, Defs.AppExeName);
        using var key = Registry.LocalMachine.CreateSubKey(Defs.UninstallKeyPath, writable: true);
        _transaction.Record("卸载登记", _uninstall!.Restore);
        key.SetValue("DisplayName", "NetPeek");
        key.SetValue("DisplayVersion", VersionText());
        key.SetValue("DisplayIcon", exe + ",0");
        key.SetValue("InstallLocation", InstallDir);
        key.SetValue(Defs.InstallVolumeValue, _volumeId.ToString("D"), RegistryValueKind.String);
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

        var volume = InstallVolume.Query(dir);
        CheckRegisteredVolume();
        var need = RequiredSpace(dir);
        if (volume.AvailableBytes < need)
            throw new InvalidOperationException(
                $"卷 {volume.Root} 空间不足：需要约 {FormatSize(need)}，可用 {FormatSize(volume.AvailableBytes)}。");
    }

    public static long RequiredSpace(string dir) => checked(RequiredBytes() + 16L * 1024 * 1024
        + InstallFile.Measure(Path.Combine(dir, Defs.AppExeName), false)
        + InstallFile.Measure(Path.Combine(dir, Defs.CollectorRelDir), true)
        + InstallFile.Measure(Path.Combine(dir, Defs.SetupExeName), false));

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
        try { new DirectoryInfo(dir).SetAccessControl(InstallDirSecurity()); }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or PrivilegeNotHeldException)
        {
            throw new InvalidOperationException("无法设置安装目录的访问权限（" + dir + "）。请选择本机 NTFS 或 ReFS 磁盘上的目录。", ex);
        }
    }

    private static DirectorySecurity InstallDirSecurity(bool allowUsers = true)
    {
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
        if (allowUsers)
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
        return sec;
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

    public const string BootstrapperName = "MicrosoftEdgeWebview2Setup.exe";

    public static void InstallViaBootstrapper(string bootstrapper)
    {
        // 落到受保护目录而不是 %TEMP%，避免提权进程旁路加载来自可写目录的 DLL。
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
